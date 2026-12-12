using System.Diagnostics;
using System.Runtime.CompilerServices;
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
        : this(configService, envService, CreateDefaultCookieCoordinator(configService))
    {
    }

    public YtDlpService(ConfigService configService, EnvironmentService envService, CookieAcquisitionCoordinator cookieCoordinator)
        : this(configService, envService, cookieCoordinator, new YangshipinDownloadService(configService))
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

    internal static CookieAcquisitionCoordinator CreateDefaultCookieCoordinator(
        ConfigService config, Func<string, bool>? allowCredentials = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var temporary = Path.Combine(config.ConfigDirectory, "temp", "cookies");
        if (allowCredentials != null)
            CookieFileLease.CleanupStaleFiles(temporary, DateTime.UtcNow, TimeSpan.FromDays(1));

        return new CookieAcquisitionCoordinator(config, new PlatformCookieVault(config.ConfigDirectory),
            new BrowserProfileDiscoveryService(),
            new CookieHealthStore(config.ConfigDirectory) { SessionOnly = allowCredentials != null },
            new EmptyManagedLoginSessionService(), temporary)
        {
            AllowCredentials = allowCredentials
        };
    }

    private string Executable => string.IsNullOrWhiteSpace(_envService.Status.YtDlpPath)
        ? "yt-dlp" : _envService.Status.YtDlpPath;

    // The lease spans the whole consumer operation. Only moving to the next item
    // means the attempt failed. Return/break disposes it without retrying.
    private async IAsyncEnumerable<CookieAttempt> AttemptsAsync(string url, Attempts state,
        [EnumeratorCancellation] CancellationToken ct, Action<string>? log = null)
    {
        var attempts = await _cookieCoordinator.BuildAttemptsAsync(url, ct);
        for (var index = 0; index < attempts.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = attempts[index];
            CookieArgumentLease? lease = null;
            state.Begin();
            try
            {
                lease = await _cookieCoordinator.AcquireArgumentsAsync(attempt, url, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                state.AcquisitionError = SensitiveText.Redact($"无法获取站点凭据：{ex.Message}");
                state.Last.Add($"ERROR: {state.AcquisitionError}");
            }

            if (lease != null)
            {
                await using (lease)
                {
                    state.Arguments = lease.Arguments;
                    yield return attempt;
                }
            }

            state.Collect(index + 1, attempt.Source);
            var failure = await _cookieCoordinator.ClassifyAndRecordFailureAsync(attempt, state.Last, ct);
            if (!failure.ShouldTryNextCookieSource)
                break;
            if (lease != null && index + 1 < attempts.Count)
                log?.Invoke("[yt-dlp] retrying with next cookie strategy...");
        }
    }

    private sealed class Attempts
    {
        public IReadOnlyList<string> Arguments { get; set; } = [];
        public List<string> Last { get; } = [];
        public List<string> All { get; } = [];
        public List<string> Diagnostics { get; } = [];
        public string? AcquisitionError { get; set; }
        public int ExitCode { get; set; } = -1;
        public bool Started { get; private set; }

        public void Begin()
        {
            Started = true;
            Last.Clear();
            AcquisitionError = null;
            Arguments = [];
            ExitCode = -1;
        }

        public void Collect(int index, CookieSourceKind source)
        {
            All.AddRange(Last);
            var result = AcquisitionError == null ? $"yt-dlp 退出码 {ExitCode}" : "凭据获取失败";
            Diagnostics.Add($"尝试 {index}（{source}）：{result}");
            Diagnostics.AddRange(Last);
        }

        public string Reason(string url) => YtDlpDiagnostics.BuildDownloadFailureMessageForAttempts(url, All, Last, ExitCode);
    }

    private async Task<ProcessOutput> ProbeAsync(List<string> args, Attempts state, CancellationToken ct)
    {
        var result = await MediaProcessRunner.RunProcessAsync(Executable, args, ct: ct);
        ct.ThrowIfCancellationRequested();
        state.ExitCode = result.ExitCode;
        foreach (var line in YtDlpMetadataParser.EnumerateProcessLines(result.StandardError))
            state.Last.Add(YtDlpDiagnostics.RedactCookieArgumentValues(line, state.Arguments));
        return result;
    }

    public async Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (YangshipinUrlParser.IsYangshipinVideoUrl(url))
            return await _yangshipinDownloadService.GetVideoInfoAsync(url, ct);

        if (DownloadRouteResolver.TryCreateLocalVideoInfo(url, out var localInfo))
            return localInfo;

        var state = new Attempts();
        try
        {
            url = await _douyinUrlResolver.ResolveAsync(url, ct);
            await foreach (var attempt in AttemptsAsync(url, state, ct))
            {
                var args = new YtDlpArgumentBuilder(_configService.Config).BuildVideoInfoArgs(url, state.Arguments);
                var result = await ProbeAsync(args, state, ct);
                if (result.ExitCode == 0 && YtDlpMetadataParser.ParseVideoInfoOutput(result.StandardOutput, url) is { } info)
                {
                    await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
                    return info;
                }

                if (result.ExitCode == 0)
                    state.Last.Add("ERROR: yt-dlp 未返回完整、有效的视频信息。");
                else if (state.Last.Count == 0)
                    state.Last.Add($"ERROR: yt-dlp 解析失败（退出码 {result.ExitCode}）。");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = SensitiveText.Redact($"ERROR: {ex.Message}");
            state.Last.Clear();
            state.Last.Add(error);
            state.All.Add(error);
            state.Diagnostics.Add(error);
            Debug.WriteLine($"[YtDlpService] GetVideoInfo failed: {error}");
        }

        // A second unattended request must not repeat a rate limit or a login challenge.
        if (StopOnAccessFailure)
        {
            var failure = CookieFailureClassifier.Classify(MediaPlatformResolver.Resolve(url).Id, state.Last);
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
                if (await _imageNotes.GetImageNoteInfoAsync(url, ct) is { } info)
                    return info;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var message = SensitiveText.Redact($"ERROR: 图文解析失败：{ex.Message}");
                Debug.WriteLine($"[YtDlpService] Xiaohongshu image fallback failed: {message}");
            }
        }

        ct.ThrowIfCancellationRequested();
        // Other routes may still be downloadable without a metadata preview.
        // Keep that contract while YouTube surfaces the cause needed for recovery.
        if (MediaPlatformResolver.Resolve(url).Id != "youtube")
            return null;

        throw new VideoInfoFetchException(state.Reason(url), state.Diagnostics);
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

        var state = new Attempts();
        PlaylistFetchResult? last = null;
        PlaylistFetchResult? best = null;
        try
        {
            await foreach (var attempt in AttemptsAsync(url, state, ct))
            {
                var args = new YtDlpArgumentBuilder(_configService.Config).BuildPlaylistInfoArgs(url, state.Arguments);
                var result = await ProbeAsync(args, state, ct);
                last = YtDlpMetadataParser.ParsePlaylistFetchOutput(
                    result.StandardOutput, string.Join("\n", state.Last), result.ExitCode, url);
                if (last.IsSuccess)
                {
                    await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
                    return last;
                }
                if (last.Info.Urls.Count > (best?.Info.Urls.Count ?? 0))
                    best = last;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var message = SensitiveText.Redact(ex.Message);
            Debug.WriteLine($"[YtDlpService] FetchPlaylistInfo failed: {message}");
            return best ?? PlaylistFetchResult.Failure(empty, message);
        }

        if (state.AcquisitionError is { } error)
            last = PlaylistFetchResult.Failure(empty, error);
        return best ?? last ?? PlaylistFetchResult.Failure(empty, "未能获取合集信息。");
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

        var state = new Attempts();
        try
        {
            if (DouyinUrlParser.Parse(task.Url).RequiresExpansion)
                logCallback?.Invoke("[yt-dlp] 正在解析抖音分享链接...");
            var downloadUrl = await _douyinUrlResolver.ResolveAsync(task.Url, ct);
            await foreach (var attempt in AttemptsAsync(downloadUrl, state, ct, logCallback))
            {
                var result = await DownloadAttemptAsync(task, downloadUrl, attempt, state, progress, logCallback, ct);
                if (result == DownloadOutcome.Completed)
                    return;
                if (result == DownloadOutcome.TerminalFailure)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            task.MarkCancelledUnlessPaused();
            throw;
        }
        catch (Exception ex) when (!state.Started)
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = SensitiveText.Redact(ex.Message);
            logCallback?.Invoke($"[yt-dlp] 下载链接或 Cookie 策略初始化失败: {task.ErrorMessage}");
            return;
        }

        if (IsXiaohongshuUrl(task.Url))
        {
            logCallback?.Invoke("[yt-dlp] Xiaohongshu extractor failed; trying image fallback...");
            if (await _imageNotes.TryDownloadAsync(task, progress, logCallback, ct))
                return;
        }

        task.Status = DownloadStatus.Failed;
        task.ErrorMessage = state.Reason(task.Url);
        logCallback?.Invoke($"[yt-dlp] failed (exit code: {state.ExitCode})");
    }

    private enum DownloadOutcome { Completed, ClassifyFailure, TerminalFailure }

    private async Task<DownloadOutcome> DownloadAttemptAsync(DownloadTask task, string downloadUrl, CookieAttempt attempt,
        Attempts state, IProgress<DownloadProgress>? progress, Action<string>? logCallback, CancellationToken ct)
    {
        var aria2cPath = _configService.Config.UseAria2c ? _envService.GetAria2cPath() : null;
        if (_configService.Config.UseAria2c && string.IsNullOrWhiteSpace(aria2cPath))
            logCallback?.Invoke("[yt-dlp] aria2c 已启用但未找到 aria2c.exe，已回退到 yt-dlp 内置下载器。");

        var args = new YtDlpArgumentBuilder(_configService.Config)
            .BuildDownloadArgs(task, state.Arguments, aria2cPath, downloadUrl, _envService.Status.FfmpegPath);
        var strategyTag = attempt.Source switch
        {
            CookieSourceKind.Anonymous => "匿名访问",
            CookieSourceKind.LegacyScoped => "平台手动 Cookie",
            CookieSourceKind.Browser => $"浏览器 {attempt.BrowserProfile?.BrowserName}",
            CookieSourceKind.ManagedSession => "托管登录",
            _ => "未知策略"
        };

        logCallback?.Invoke($"[yt-dlp] start ({strategyTag}): {SensitiveText.Redact(task.Url)}");

        var stderrLines = state.Last;
        string? capturedOutputPath = null;
        var finalPathReported = false;
        ProcessOutput processOutput;

        try
        {
            processOutput = await MediaProcessRunner.RunDownloadProcessAsync(
                Executable,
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
                            state.Arguments));
                },
                line =>
                {
                    stderrLines.Add(YtDlpDiagnostics.RedactCookieArgumentValues(line, state.Arguments));
                    logCallback?.Invoke($"[stderr] {stderrLines[^1]}");
                },
                ct);
        }
        catch (TimeoutException ex)
        {
            stderrLines.Add(SensitiveText.Redact($"ERROR: {ex.Message}"));
            state.All.AddRange(stderrLines);
            logCallback?.Invoke($"[yt-dlp] {ex.Message}");
            return DownloadOutcome.TerminalFailure;
        }

        state.ExitCode = processOutput.ExitCode;
        ct.ThrowIfCancellationRequested();
        if (processOutput.ExitCode == 0)
        {
            var outputFile = YtDlpOutputResolver.ResolveOutputFile(capturedOutputPath, task, finalPathReported);
            var fileSize = File.Exists(outputFile) ? new FileInfo(outputFile).Length : 0;
            if (fileSize == 0)
            {
                const string missingOutput = "ERROR: 未找到输出文件或输出文件为空";
                stderrLines.Add(missingOutput);
                state.All.AddRange(stderrLines);
                logCallback?.Invoke($"[yt-dlp] {missingOutput}");
                return DownloadOutcome.TerminalFailure;
            }

            await _cookieCoordinator.RecordSuccessAsync(attempt, ct);
            task.OutputFilePath = outputFile!;
            task.FileSize = fileSize;
            task.DownloadedSize = fileSize;
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;
            logCallback?.Invoke($"[yt-dlp] completed: {task.Title}");
            return DownloadOutcome.Completed;
        }
        return DownloadOutcome.ClassifyFailure;
    }

    public static bool IsXiaohongshuUrl(string url)
        => MediaPlatformResolver.Resolve(url).Id == "xiaohongshu";
}

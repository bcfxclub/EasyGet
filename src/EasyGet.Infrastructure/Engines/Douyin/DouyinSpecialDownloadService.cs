using EasyGet.Models;
using static EasyGet.Services.DouyinTaskEventLog;

namespace EasyGet.Services;

public sealed class DouyinSpecialDownloadService : IDouyinSpecialDownloadService, IDouyinSidecarHealthService
{
    internal const string DouyinCookieEnvironmentVariableName = "EASYGET_DOUYIN_COOKIE";
    private const string SensitiveValueRedaction = "[redacted]";

    private readonly IDouyinSidecarProcessRunner _runner;

    public DouyinSpecialDownloadService()
        : this(new DouyinSidecarProcessRunner())
    {
    }

    internal DouyinSpecialDownloadService(IDouyinSidecarProcessRunner runner)
    {
        _runner = runner;
    }

    public async Task<DouyinSidecarHealthResult> CheckHealthAsync(CancellationToken ct = default)
    {
        try
        {
            await foreach (var line in _runner.RunSelfTestAsync(ct))
            {
                if (!DouyinSidecarMessageParser.TryParse(line, out var message))
                    continue;

                if (message.Kind is DouyinSidecarEventKind.Success or DouyinSidecarEventKind.Failed)
                    return BuildHealthResult(message);
            }

            return new DouyinSidecarHealthResult(
                false,
                "抖音 sidecar 异常 · 未返回自检结果",
                [],
                [],
                "Douyin sidecar did not return a health summary.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = FormatUserFacingError(RedactSensitiveText(ex.Message, ""));
            return new DouyinSidecarHealthResult(
                false,
                $"抖音 sidecar 异常 · {message}",
                [],
                [],
                message);
        }
    }

    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default)
        => await DownloadCoreAsync(task, progress, logCallback, cancellationToken, config: null);

    public async Task DownloadAsync(
        DownloadTask task,
        AppConfig config,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default)
        => await DownloadCoreAsync(task, progress, logCallback, cancellationToken, config);

    public async Task<DouyinDiscoveryResult> DiscoverAsync(
        DouyinDiscoveryRequest request,
        AppConfig config,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default)
    {
        var sidecarRequest = DouyinSidecarDiscoveryRequest.FromRequest(request, config);

        try
        {
            await foreach (var line in _runner.RunDiscoveryAsync(sidecarRequest, cancellationToken))
            {
                if (!DouyinSidecarMessageParser.TryParse(line, out var message))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        logCallback?.Invoke(RedactSensitiveText(line, sidecarRequest.Cookie));

                    continue;
                }

                switch (message.Kind)
                {
                    case DouyinSidecarEventKind.Success when message.IsDiscovery:
                        return BuildDiscoveryResult(message);
                    case DouyinSidecarEventKind.Success:
                        throw new InvalidOperationException("Douyin sidecar returned a non-discovery success summary.");
                    case DouyinSidecarEventKind.Failed:
                        throw new InvalidOperationException(
                            FormatUserFacingError(
                                RedactSensitiveText(
                                    SelectFirstNonEmpty(message.Error, message.Message, "Douyin discovery failed."),
                                    sidecarRequest.Cookie)));
                    case DouyinSidecarEventKind.Cancelled:
                        throw new OperationCanceledException(
                            SelectFirstNonEmpty(message.Message, "Douyin discovery was cancelled."),
                            cancellationToken);
                    case DouyinSidecarEventKind.Log:
                    case DouyinSidecarEventKind.Progress:
                        var logMessage = RedactSensitiveText(
                            SelectFirstNonEmpty(message.Message, message.RawLine),
                            sidecarRequest.Cookie);
                        if (!string.IsNullOrWhiteSpace(logMessage))
                            logCallback?.Invoke(logMessage);
                        break;
                }
            }

            throw new InvalidOperationException("Douyin sidecar did not return a discovery summary.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                FormatUserFacingError(RedactSensitiveText(ex.Message, sidecarRequest.Cookie)),
                ex);
        }
    }

    private async Task DownloadCoreAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress,
        Action<string>? logCallback,
        CancellationToken cancellationToken,
        AppConfig? config)
    {
        task.Status = DownloadStatus.Downloading;

        var request = DouyinSidecarRequest.FromTask(task, config);

        try
        {
            var sawTerminalSummary = false;

            await foreach (var line in _runner.RunAsync(request, cancellationToken))
            {
                if (!DouyinSidecarMessageParser.TryParse(line, out var message))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        logCallback?.Invoke(RedactSensitiveText(line, request.Cookie));

                    continue;
                }

                switch (message.Kind)
                {
                    case DouyinSidecarEventKind.Progress:
                        ApplyOutcomeCounts(task, message);
                        if (!sawTerminalSummary && TryMapProgress(message, out var mappedProgress))
                        {
                            progress?.Report(mappedProgress);
                            AppendTaskEvent(task, $"进度 {mappedProgress.Percent:F0}%");
                        }
                        break;
                    case DouyinSidecarEventKind.Success:
                        if (!sawTerminalSummary)
                        {
                            ApplySuccessSummary(task, message);
                            AppendTaskEvent(
                                task,
                                FormatTerminalEvent(
                                    "已完成",
                                    RedactSensitiveText(message.Message, request.Cookie)));
                            AppendTaskEvent(
                                task,
                                DouyinOutputHintFormatter.FormatLiveHlsPlaylistWarning(
                                    DouyinOutputHintFormatter.CountLiveHlsPlaylistFiles(
                                        task.Url,
                                        task.OutputFilePaths)));
                            AppendTaskEvent(
                                task,
                                RedactSensitiveText(
                                    FormatLiveRoomSummary(message),
                                    request.Cookie));
                            AppendTaskEvent(task, FormatTranscriptSummary(message));
                            AppendTaskEvent(task, FormatDatabaseSummary(message));
                            AppendTaskEvent(task, FormatAuthorSummary(message));
                            sawTerminalSummary = true;
                        }
                        break;
                    case DouyinSidecarEventKind.Failed:
                        if (!sawTerminalSummary)
                        {
                            ApplyFailureSummary(task, message);
                            task.ErrorMessage = FormatUserFacingError(
                                RedactSensitiveText(task.ErrorMessage, request.Cookie));
                            AppendTaskEvent(task, FormatTerminalEvent("失败", SelectFirstNonEmpty(task.ErrorMessage, message.Message)));
                            sawTerminalSummary = true;
                        }
                        break;
                    case DouyinSidecarEventKind.Cancelled:
                        if (!sawTerminalSummary)
                        {
                            ApplyCancelledSummary(task, message);
                            AppendTaskEvent(
                                task,
                                FormatTerminalEvent(
                                    "已取消",
                                    RedactSensitiveText(message.Message, request.Cookie)));
                            sawTerminalSummary = true;
                        }
                        break;
                    case DouyinSidecarEventKind.Log:
                        var logMessage = RedactSensitiveText(
                            SelectFirstNonEmpty(message.Message, message.RawLine),
                            request.Cookie);
                        logCallback?.Invoke(logMessage);
                        AppendTaskEvent(task, logMessage);
                        break;
                }
            }

            if (task.Status == DownloadStatus.Downloading)
            {
                task.Status = DownloadStatus.Failed;
                task.ErrorMessage = "Douyin sidecar did not return a terminal summary.";
                AppendTaskEvent(task, task.ErrorMessage);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (task.Status == DownloadStatus.Paused)
            {
                task.ErrorMessage = "";
                return;
            }

            ApplyCancelledSummary(task, new DouyinSidecarMessage
            {
                Kind = DouyinSidecarEventKind.Cancelled
            });
        }
        catch (Exception ex)
        {
            if (task.Status is DownloadStatus.Failed or DownloadStatus.Cancelled)
                return;

            var message = FormatUserFacingError(RedactSensitiveText(ex.Message, request.Cookie));
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = message;
            AppendTaskEvent(task, message);
            logCallback?.Invoke($"[douyin-sidecar] failed: {message}");
        }
    }

    internal static bool TryMapProgress(DouyinSidecarMessage message, out DownloadProgress progress)
    {
        progress = new DownloadProgress();
        if (message.Kind != DouyinSidecarEventKind.Progress)
            return false;

        var downloaded = NormalizeNonNegativeInt64(message.DownloadedBytes);
        var total = NormalizeNonNegativeInt64(message.TotalBytes);
        var percent = NormalizeFiniteValue(message.Percent);
        if (percent <= 0 && total > 0 && downloaded > 0)
            percent = downloaded * 100d / total;

        progress = new DownloadProgress
        {
            Percent = Math.Clamp(percent, 0, 100),
            Speed = Math.Max(0, NormalizeFiniteValue(message.SpeedBytesPerSecond)),
            Eta = Math.Max(0, NormalizeFiniteValue(message.EtaSeconds)),
            Downloaded = downloaded,
            Total = total,
            RawLine = message.RawLine
        };
        return true;
    }

    private static DouyinDiscoveryResult BuildDiscoveryResult(DouyinSidecarMessage message)
    {
        var discoveryType = SelectFirstNonEmpty(message.DiscoveryType, "unknown");
        var itemCount = message.DiscoveryItemCount ?? message.DiscoveryItems.Count;
        return new DouyinDiscoveryResult(
            DiscoveryType: discoveryType,
            OutputFilePath: message.OutputFilePath,
            ItemCount: Math.Max(0, itemCount),
            Items: message.DiscoveryItems,
            Keyword: message.DiscoveryKeyword,
            Limit: message.DiscoveryLimit,
            SearchMax: message.DiscoverySearchMax);
    }

    private static DouyinSidecarHealthResult BuildHealthResult(DouyinSidecarMessage message)
    {
        var checkedModules = message.SelfTestCheckedModules;
        var failedModules = message.SelfTestFailedModules;
        var isAvailable = message.Kind == DouyinSidecarEventKind.Success
                          && message.SelfTestImportsOk != false
                          && failedModules.Count == 0;
        if (isAvailable)
        {
            var status = checkedModules.Count > 0
                ? $"抖音 sidecar 可用 · 已检查 {checkedModules.Count} 个模块"
                : "抖音 sidecar 可用";
            return new DouyinSidecarHealthResult(true, status, checkedModules, failedModules);
        }

        var error = SelectFirstNonEmpty(message.Error, message.Message, "Douyin sidecar self-test failed.");
        var statusText = failedModules.Count > 0
            ? $"抖音 sidecar 异常 · 失败模块 {string.Join("、", failedModules)}"
            : $"抖音 sidecar 异常 · {error}";
        return new DouyinSidecarHealthResult(false, statusText, checkedModules, failedModules, error);
    }

    internal static void ApplySuccessSummary(DownloadTask task, DouyinSidecarMessage message)
    {
        ApplySummaryMetadata(task, message, useDefaultDouyinPlatform: true);
        ApplyOutcomeCounts(task, message);
        var outputResolver = new DouyinOutputFileResolver(task.OutputDirectory);

        if (!string.IsNullOrWhiteSpace(message.OutputFilePath))
        {
            var outputFilePath = message.OutputFilePath.Trim();
            if (!outputResolver.IsSafeFilePath(outputFilePath))
            {
                task.Status = DownloadStatus.Failed;
                task.ErrorMessage = "Douyin sidecar returned output file outside the task output directory.";
                return;
            }

            task.OutputFilePath = outputFilePath;
        }

        task.OutputFilePaths = outputResolver.Collect(
            task.OutputFilePath, message.OutputFilePaths, message.ManifestPath);

        var fileSize = NormalizeNonNegativeInt64(message.FileSizeBytes);
        if (fileSize > 0)
        {
            task.FileSize = fileSize;
            task.DownloadedSize = fileSize;
        }
        else if (task.FileSize > 0)
        {
            task.DownloadedSize = task.FileSize;
        }

        task.Progress = 100;
        task.ErrorMessage = "";
        task.Status = DownloadStatus.Completed;
    }

    internal static void ApplyFailureSummary(DownloadTask task, DouyinSidecarMessage message)
    {
        ApplySummaryMetadata(task, message, useDefaultDouyinPlatform: true);
        ApplyOutcomeCounts(task, message);

        task.Status = DownloadStatus.Failed;
        task.ErrorMessage = SelectFirstNonEmpty(
            message.Error,
            message.Message,
            "Douyin sidecar failed.");
    }

    internal static void ApplyCancelledSummary(DownloadTask task, DouyinSidecarMessage message)
    {
        ApplySummaryMetadata(task, message, useDefaultDouyinPlatform: false);
        ApplyOutcomeCounts(task, message);

        if (task.Status == DownloadStatus.Paused)
        {
            task.ErrorMessage = "";
            return;
        }

        task.Status = DownloadStatus.Cancelled;
        task.ErrorMessage = "";
    }

    private static void ApplySummaryMetadata(
        DownloadTask task,
        DouyinSidecarMessage message,
        bool useDefaultDouyinPlatform)
    {
        if (!string.IsNullOrWhiteSpace(message.Title))
            task.Title = message.Title.Trim();

        if (!string.IsNullOrWhiteSpace(message.Platform))
            task.Platform = message.Platform.Trim();
        else if (useDefaultDouyinPlatform && string.IsNullOrWhiteSpace(task.Platform))
            task.Platform = "Douyin";

        if (message.DurationSeconds is { } durationSeconds)
            task.Duration = Math.Max(0, NormalizeFiniteValue(durationSeconds));

        if (!string.IsNullOrWhiteSpace(message.ThumbnailUrl))
            task.ThumbnailUrl = message.ThumbnailUrl.Trim();
    }

    private static void ApplyOutcomeCounts(DownloadTask task, DouyinSidecarMessage message)
    {
        if (message.SuccessCount.HasValue)
            task.DouyinSuccessCount = Math.Max(0, message.SuccessCount.Value);
        if (message.FailedCount.HasValue)
            task.DouyinFailedCount = Math.Max(0, message.FailedCount.Value);
        if (message.SkippedCount.HasValue)
            task.DouyinSkippedCount = Math.Max(0, message.SkippedCount.Value);
    }

    private static double NormalizeFiniteValue(double? value)
    {
        var number = value ?? 0;
        return double.IsFinite(number) ? number : 0;
    }

    private static long NormalizeNonNegativeInt64(long? value)
        => Math.Max(0, value ?? 0);

    internal static bool IsDouyinManifestPath(string path)
        => DouyinOutputFileResolver.IsDouyinManifestPath(path);

    private static string SelectFirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

    internal static string RedactSensitiveText(string? text, params string?[] sensitiveValues)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var redacted = text;
        foreach (var value in sensitiveValues)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            redacted = redacted.Replace(value, SensitiveValueRedaction, StringComparison.Ordinal);
        }

        return redacted;
    }

    internal static string FormatUserFacingError(string? rawMessage)
    {
        var message = SelectFirstNonEmpty(rawMessage, "Douyin sidecar failed.");
        if (IsAlreadyActionableDouyinError(message))
            return message;

        var normalized = message.ToLowerInvariant();
        var prefix = "";
        if (IsCommandLineArgumentError(normalized))
        {
            var detail = message
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(line => line.Contains(": error:", StringComparison.OrdinalIgnoreCase))
                ?? message;
            return $"抖音专项组件启动参数异常，请更新或重新安装 EasyGet 后重试。原始信息：{detail}";
        }

        if (ContainsAny(normalized, "sidecar was not found", "failed to start douyin sidecar", "no such file"))
        {
            prefix = "抖音专项引擎不可用，请确认 sidecar 已随 EasyGet 发布或重新运行发布构建。";
        }
        else if (ContainsAny(normalized, "cookie", "cookies", "login", "loginrequired", "请先登录", "登录", "permission", "权限", "401", "403"))
        {
            prefix = "抖音 Cookie 或登录态可能失效，请在设置中更新 Cookie 后重试。";
        }
        else if (ContainsAny(normalized, "429", "rate limit", "ratelimit", "too many requests", "限流", "请求频繁", "anti-bot", "captcha", "验证码"))
        {
            prefix = "抖音请求被限流或触发风控，请降低并发、稍后重试，必要时更新 Cookie。";
        }
        else if (ContainsAny(normalized, "proxy", "timed out", "timeout", "connection", "connect", "network", "dns", "代理", "网络", "连接"))
        {
            prefix = "抖音网络或代理连接失败，请检查网络、代理设置和本机防火墙后重试。";
        }

        return string.IsNullOrWhiteSpace(prefix)
            ? message
            : $"{prefix} 原始信息：{message}";
    }

    private static bool IsAlreadyActionableDouyinError(string message)
        => message.StartsWith("抖音 Cookie", StringComparison.Ordinal)
           || message.StartsWith("抖音请求", StringComparison.Ordinal)
           || message.StartsWith("抖音网络", StringComparison.Ordinal)
           || message.StartsWith("抖音专项引擎", StringComparison.Ordinal)
           || message.StartsWith("抖音专项组件启动参数", StringComparison.Ordinal);

    private static bool IsCommandLineArgumentError(string normalizedMessage)
        => ContainsAny(
            normalizedMessage,
            "the following arguments are required:",
            "unrecognized arguments:",
            "invalid choice:",
            "expected one argument");

    private static bool ContainsAny(string value, params string[] needles)
        => needles.Any(needle => value.Contains(needle, StringComparison.Ordinal));
}

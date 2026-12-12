using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace EasyGet.Services;

public sealed record ToolUpdateCheckResult(
    string ToolName,
    bool IsInstalled,
    string CurrentVersion,
    string? LatestVersion,
    bool IsUpdateAvailable,
    string? ErrorMessage);

public class EnvironmentService : IEnvironmentProbe
{
    internal const string YtDlpLatestReleaseApiUrl = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    internal const string FfmpegReleaseVersionUrl = "https://www.gyan.dev/ffmpeg/builds/release-version";
    internal const string ToolUpdaterUserAgent = "EasyGet-ToolUpdater";

    private static readonly HttpClient HttpClient = CreateDefaultToolHttpClient();
    private const int ToolDownloadMaxAttempts = 3;
    private readonly ConfigService? _configService;
    private readonly Func<string, string, Task<(bool found, string version, string path)>>? _checkToolAsync;
    private readonly Func<HttpClient>? _httpClientFactory;
    private readonly object _probeLock = new();
    private Task<EnvironmentStatus>? _inFlight;

    private string ToolsDirectory => _configService?.ToolsDirectory ?? ConfigService.GetToolsDirectory();

    public EnvironmentStatus Status { get; private set; } = new();

    public EnvironmentService()
        : this(null, null, null)
    {
    }

    public EnvironmentService(ConfigService configService)
        : this(configService, null, null)
    {
    }

    internal EnvironmentService(Func<string, string, Task<(bool found, string version, string path)>>? checkToolAsync)
        : this(null, checkToolAsync, null)
    {
    }

    internal EnvironmentService(
        ConfigService? configService,
        Func<string, string, Task<(bool found, string version, string path)>>? checkToolAsync,
        Func<HttpClient>? httpClientFactory)
    {
        _configService = configService;
        _checkToolAsync = checkToolAsync;
        _httpClientFactory = httpClientFactory;
    }

    public Task<EnvironmentStatus> CheckEnvironmentAsync() => StartProbe(afterInstallation: false);

    private Task<EnvironmentStatus> StartProbe(bool afterInstallation)
    {
        lock (_probeLock)
        {
            // Concurrent readers share the same two processes. A tool replacement always
            // queues a fresh pair after any probe that could still see the old executable.
            if (_inFlight is { IsCompleted: false } pending)
                return afterInstallation ? _inFlight = ProbeAsync(pending) : pending;
            return _inFlight = ProbeAsync(null);
        }
    }

    private async Task<EnvironmentStatus> ProbeAsync(Task<EnvironmentStatus>? previous)
    {
        if (previous is not null)
            await ((Task)previous).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        var ytDlp = CheckToolAsync("yt-dlp", "--version");
        var ffmpeg = CheckToolAsync("ffmpeg", "-version");
        await Task.WhenAll(ytDlp, ffmpeg).ConfigureAwait(false);
        var yt = await ytDlp;
        var ff = await ffmpeg;
        return Status = new EnvironmentStatus
        {
            HasBeenChecked = true,
            YtDlpFound = yt.found,
            YtDlpError = yt.error,
            YtDlpVersion = yt.version,
            YtDlpPath = yt.path,
            FfmpegFound = ff.found,
            FfmpegError = ff.error,
            FfmpegVersion = ff.version,
            FfmpegPath = ff.path
        };
    }

    public async Task<EnvironmentStatus> InstallMissingToolsAsync(IProgress<string>? log = null, CancellationToken ct = default)
    {
        var currentStatus = await CheckEnvironmentAsync();

        var missingTools = currentStatus.GetMissingToolNames();
        if (missingTools.Count == 0)
        {
            log?.Report("环境已就绪，无需安装。");
            return Status;
        }

        Directory.CreateDirectory(ToolsDirectory);

        foreach (var tool in missingTools)
        {
            log?.Report($"正在安装 {tool}...");
            await InstallToolAsync(tool, log, ct);
        }

        var updated = await StartProbe(afterInstallation: true);
        log?.Report(updated.IsReady ? "环境安装完成。" : "环境安装未完成，请检查网络或手动安装。");
        return updated;
    }

    public Task<bool> UpdateYtDlpAsync(IProgress<string>? log = null, CancellationToken ct = default)
        => UpdateToolAsync("yt-dlp", log, ct);

    public Task<bool> UpdateFfmpegAsync(IProgress<string>? log = null, CancellationToken ct = default)
        => UpdateToolAsync("ffmpeg", log, ct);

    public async Task<IReadOnlyList<ToolUpdateCheckResult>> CheckToolUpdatesAsync(
        IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var current = await CheckEnvironmentAsync();

        log?.Report("正在获取 yt-dlp 与 ffmpeg 的最新版本...");
        using var http = RentToolHttpClient();
        var ytDlpTask = FetchLatestVersionAsync("yt-dlp", http.Client, ct);
        var ffmpegTask = FetchLatestVersionAsync("ffmpeg", http.Client, ct);
        await Task.WhenAll(ytDlpTask, ffmpegTask);

        var results = new[]
        {
            CreateToolUpdateCheckResult("yt-dlp", current.YtDlpFound, current.YtDlpVersion, await ytDlpTask),
            CreateToolUpdateCheckResult("ffmpeg", current.FfmpegFound, current.FfmpegVersion, await ffmpegTask)
        };

        var available = results.Count(result => result.IsUpdateAvailable);
        log?.Report(available > 0
            ? $"发现 {available} 个组件可更新。"
            : results.Any(result => !string.IsNullOrWhiteSpace(result.ErrorMessage))
                ? "已检测本地组件，但未能获取全部最新版本。"
                : "组件已是最新。");
        return results;
    }

    internal static Uri GetToolDownloadUri(string tool) => tool.ToLowerInvariant() switch
    {
        "yt-dlp" => new Uri("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe"),
        "ffmpeg" => new Uri("https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "Unknown tool")
    };

    internal static string? FindExecutableInDirectoryTree(string rootDirectory, string executableName)
    {
        if (!Directory.Exists(rootDirectory))
            return null;

        string? firstCandidate = null;
        var binSegment = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";

        foreach (var path in Directory.EnumerateFiles(rootDirectory, executableName, SearchOption.AllDirectories))
        {
            firstCandidate ??= path;
            if (path.Contains(binSegment, StringComparison.OrdinalIgnoreCase))
                return path;
        }

        return firstCandidate;
    }

    internal static string? FindExecutableOnPath(string executableName, string? searchPath = null)
    {
        if (string.IsNullOrWhiteSpace(executableName))
            return null;

        var names = Path.HasExtension(executableName)
            ? [executableName] : new[] { $"{executableName}.exe", executableName };
        return SearchPathCandidates(searchPath, names).FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> SearchPathCandidates(string? path, params string[] names)
    {
        path ??= Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var fileName in names)
                yield return Path.Combine(directory.Trim('"'), fileName);
    }

    public string? GetAria2cPath()
    {
        var bundledPath = Path.Combine(ToolsDirectory, "aria2c.exe");
        return File.Exists(bundledPath)
            ? bundledPath
            : FindExecutableOnPath("aria2c");
    }

    private async Task InstallToolAsync(string tool, IProgress<string>? log, CancellationToken ct)
    {
        var url = GetToolDownloadUri(tool);
        var directory = Directory.CreateTempSubdirectory("easyget-tool-").FullName;
        var download = Path.Combine(directory, Path.GetFileName(url.LocalPath));
        try
        {
            using var http = RentToolHttpClient();
            await DownloadFileAsync(url, download, tool, log, ct, http.Client);
            var executable = download;
            if (tool == "ffmpeg")
            {
                log?.Report("正在解压 ffmpeg...");
                ZipFile.ExtractToDirectory(download, directory);
                executable = FindExecutableInDirectoryTree(directory, "ffmpeg.exe")
                    ?? throw new FileNotFoundException("未能在 ffmpeg 压缩包中找到 ffmpeg.exe。");
            }
            await VerifyDownloadedExecutableAsync(executable, tool, tool == "ffmpeg" ? "-version" : "--version", ct);
            ReplaceExecutable(executable, Path.Combine(ToolsDirectory, $"{tool}.exe"));
            if (tool == "ffmpeg" && FindExecutableInDirectoryTree(directory, "ffprobe.exe") is { } probe)
                ReplaceExecutable(probe, Path.Combine(ToolsDirectory, "ffprobe.exe"));
            log?.Report($"{tool} 安装完成。");
        }
        finally
        {
            StorageFiles.TryDeleteDirectory(directory);
        }
    }

    internal static async Task DownloadFileAsync(
        Uri uri,
        string targetPath,
        string toolName,
        IProgress<string>? log,
        CancellationToken ct,
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? retryDelayAsync = null)
    {
        retryDelayAsync ??= Task.Delay;

        for (var attempt = 1; attempt <= ToolDownloadMaxAttempts; attempt++)
        {
            try
            {
                await DownloadFileOnceAsync(uri, targetPath, toolName, log, ct, httpClient ?? HttpClient);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                StorageFiles.TryDeleteFile(targetPath);
                if (!ShouldRetryToolDownload(ex, attempt, ct))
                    throw;

                var delay = GetToolDownloadRetryDelay(attempt);
                log?.Report($"{toolName} 下载失败，准备重试 ({attempt}/{ToolDownloadMaxAttempts}): {ex.Message}");
                await retryDelayAsync(delay, ct);
            }
        }
    }

    private static async Task DownloadFileOnceAsync(
        Uri uri,
        string targetPath,
        string toolName,
        IProgress<string>? log,
        CancellationToken ct,
        HttpClient httpClient)
    {
        using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var lastPercent = -1;
        void Report(double progress)
        {
            var percent = (int)Math.Floor(progress);
            if (percent < lastPercent + 5 && percent != 100)
                return;
            lastPercent = percent;
            log?.Report($"{toolName} 下载中... {percent}%");
        }

        var size = response.Content.Headers.ContentLength;
        await HttpAssetTransfer.SaveAsync(response.Content, targetPath, toolName + " ",
            size is > 0 ? size : null, log is null ? null : Report, ct);
    }

    private static bool ShouldRetryToolDownload(Exception ex, int attempt, CancellationToken ct)
    {
        if (attempt >= ToolDownloadMaxAttempts || ct.IsCancellationRequested)
            return false;

        return ex switch
        {
            HttpRequestException httpEx => IsTransientStatusCode(httpEx.StatusCode),
            IOException => true,
            TaskCanceledException => true,
            _ => false
        };
    }

    private static bool IsTransientStatusCode(HttpStatusCode? statusCode)
    {
        if (statusCode is null)
            return true;

        var code = (int)statusCode.Value;
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
               || code >= 500;
    }

    private static TimeSpan GetToolDownloadRetryDelay(int attempt)
        => TimeSpan.FromSeconds(Math.Min(attempt, 3));

    private async Task<(bool found, string version, string path, string error)> CheckToolAsync(string tool, string versionArg)
    {
        if (_checkToolAsync is not null)
        {
            var (found, version, path) = await _checkToolAsync(tool, versionArg);
            return (found, version, path, "");
        }

        var name = $"{tool}.exe";
        var bundled = new[]
        {
            Path.Combine(ToolsDirectory, name),
            Path.Combine(AppContext.BaseDirectory, "tools", name),
            Path.Combine(AppContext.BaseDirectory, name)
        };
        var result = await ProbeToolCandidatesAsync(bundled.Concat(SearchPathCandidates(null, name)),
            path => GetVersionAsync(path, versionArg));
        WriteDetectionLog(tool, result.found, result.path, result.error);
        return result;
    }

    internal static async Task<(bool found, string version, string path, string error)> ProbeToolCandidatesAsync(
        IEnumerable<string> candidates,
        Func<string, Task<string>> getVersionAsync)
    {
        var failures = new List<string>();
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate))
                continue;
            try
            {
                var version = await getVersionAsync(candidate);
                if (string.IsNullOrWhiteSpace(version))
                    throw new InvalidOperationException("版本命令未返回版本信息。");
                return (true, version, candidate, "");
            }
            catch (Exception ex)
            {
                failures.Add($"{candidate}: {ex.Message}");
            }
        }
        return (false, "", "", string.Join(Environment.NewLine, failures));
    }

    private void WriteDetectionLog(string tool, bool found, string path, string error)
    {
        try
        {
            var logDirectory = Path.Combine(_configService?.ConfigDirectory
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyGet"), "logs");
            Directory.CreateDirectory(logDirectory);
            var message = found ? $"已就绪: {path}" : string.IsNullOrWhiteSpace(error) ? "未找到可执行文件" : error;
            lock (DetectionLogGate)
                File.AppendAllText(Path.Combine(logDirectory, "environment.log"),
                    $"[{DateTimeOffset.Now:O}] {tool}: {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Environment] Could not write detection log: {ex.Message}");
        }
    }

    private static readonly object DetectionLogGate = new();

    private async Task<string> GetVersionAsync(string tool, string versionArg)
    {
        var output = await RunCommandAsync(tool, versionArg);
        var firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        if (firstLine.StartsWith("ffmpeg version", StringComparison.OrdinalIgnoreCase))
        {
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 3 ? parts[2] : firstLine;
        }
        return firstLine;
    }

    internal static async Task<string> RunCommandAsync(
        string fileName,
        string arguments,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动命令: {fileName}");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await DrainProcessOutputAsync(stdoutTask, stderrTask);
            if (ct.IsCancellationRequested)
                throw;
            throw new TimeoutException($"命令执行超时: {fileName} {arguments}");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"组件检测失败（退出码 {process.ExitCode}）。");
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return CombineCommandOutput(stdout, stderr);
    }

    private static async Task DrainProcessOutputAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(1000));
        }
        catch
        {
            // 进程超时后的输出清理是 best effort。
        }
    }

    private static string CombineCommandOutput(string stdout, string stderr)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return stderr;

        if (string.IsNullOrWhiteSpace(stderr))
            return stdout;

        return $"{stdout.TrimEnd()}{Environment.NewLine}{stderr}";
    }

    private async Task<bool> UpdateToolAsync(string tool, IProgress<string>? log, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(ToolsDirectory);
            log?.Report($"正在获取并应用 {tool}...");
            await InstallToolAsync(tool, log, ct);

            var updated = await StartProbe(afterInstallation: true);
            var found = tool == "yt-dlp" ? updated.YtDlpFound : updated.FfmpegFound;
            var version = tool == "yt-dlp" ? updated.YtDlpVersion : updated.FfmpegVersion;
            log?.Report(found ? $"{tool} 已更新到 {version}。" : $"{tool} 更新失败。");
            return found;
        }
        catch (Exception ex)
        {
            log?.Report($"{tool} 更新失败: {ex.Message}");
            return false;
        }
    }

    private async Task<(string? version, string? error)> FetchLatestVersionAsync(
        string tool,
        HttpClient httpClient,
        CancellationToken ct)
    {
        try
        {
            var url = tool switch
            {
                "yt-dlp" => YtDlpLatestReleaseApiUrl,
                "ffmpeg" => FfmpegReleaseVersionUrl,
                _ => null
            };
            if (url is null)
                return (null, "未知组件");
            var text = await ReadSmallTextAsync(httpClient, new Uri(url), ct);
            var version = tool == "yt-dlp" ? ParseYtDlpLatestVersion(text) : ParseFfmpegLatestVersion(text);
            return string.IsNullOrWhiteSpace(version) ? (null, $"未能解析 {tool} 最新版本。") : (version, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (null, ex.Message);
        }
    }

    internal static ToolUpdateCheckResult CreateToolUpdateCheckResult(
        string toolName,
        bool isInstalled,
        string currentVersion,
        (string? version, string? error) latest)
    {
        var normalizedCurrent = NormalizeToolVersion(currentVersion);
        var normalizedLatest = NormalizeToolVersion(latest.version);
        return new ToolUpdateCheckResult(
            toolName,
            isInstalled,
            normalizedCurrent,
            string.IsNullOrWhiteSpace(normalizedLatest) ? null : normalizedLatest,
            IsToolUpdateAvailable(isInstalled ? normalizedCurrent : "", normalizedLatest),
            latest.error);
    }

    internal static string? ParseYtDlpLatestVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("tag_name", out var tag)
            ? NormalizeToolVersion(tag.GetString())
            : null;
    }

    internal static string? ParseFfmpegLatestVersion(string text)
        => NormalizeToolVersion(text);

    internal static string NormalizeToolVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var token = value
            .Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        token = token.Trim().TrimStart('v', 'V', 'n', 'N');
        var separator = token.IndexOfAny(['-', '+', '_']);
        if (separator > 0)
            token = token[..separator];
        return token;
    }

    internal static bool IsToolUpdateAvailable(string? currentVersion, string? latestVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion))
            return false;
        if (string.IsNullOrWhiteSpace(currentVersion))
            return true;
        return CompareToolVersions(latestVersion, currentVersion) > 0;
    }

    internal static int CompareToolVersions(string? left, string? right)
    {
        var leftParts = ParseVersionParts(left);
        var rightParts = ParseVersionParts(right);
        if (leftParts.Count == 0 && rightParts.Count == 0)
            return 0;
        if (leftParts.Count == 0)
            return -1;
        if (rightParts.Count == 0)
            return 1;

        var length = Math.Max(leftParts.Count, rightParts.Count);
        for (var i = 0; i < length; i++)
        {
            var leftPart = i < leftParts.Count ? leftParts[i] : 0;
            var rightPart = i < rightParts.Count ? rightParts[i] : 0;
            var compared = leftPart.CompareTo(rightPart);
            if (compared != 0)
                return compared;
        }

        return 0;
    }

    private static List<int> ParseVersionParts(string? value)
    {
        var normalized = NormalizeToolVersion(value);
        if (string.IsNullOrWhiteSpace(normalized))
            return [];

        var parts = new List<int>();
        foreach (var part in normalized.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var digits = new string([.. part.TakeWhile(char.IsDigit)]);
            if (!int.TryParse(digits, out var number))
                return [];
            parts.Add(number);
        }

        return parts;
    }

    internal static void ReplaceExecutable(string sourcePath, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("找不到已下载的组件文件。", sourcePath);

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? ConfigService.GetToolsDirectory());
        var backupPath = targetPath + ".old";
        StorageFiles.TryDeleteFile(backupPath);

        if (File.Exists(targetPath))
        {
            try
            {
                File.Move(targetPath, backupPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("无法替换正在使用的文件，请先暂停或完成下载任务后重试。", ex);
            }
        }

        try
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
            StorageFiles.TryDeleteFile(backupPath);
        }
        catch
        {
            if (File.Exists(backupPath) && !File.Exists(targetPath))
                File.Move(backupPath, targetPath);
            throw;
        }
    }

    private async Task VerifyDownloadedExecutableAsync(
        string path,
        string toolName,
        string versionArg,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var version = await GetVersionAsync(path, versionArg);
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException($"下载的 {toolName} 无法运行，已取消替换。");
    }

    private static async Task<string> ReadSmallTextAsync(HttpClient httpClient, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (uri.Host.Contains("github", StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return (await HttpAssetTransfer.ReadTextAsync(response.Content, 2 * 1024 * 1024, ct)).Trim();
    }

    internal HttpClient CreateToolHttpClient()
        => RentToolHttpClient().Client;

    private ToolHttpClientLease RentToolHttpClient()
    {
        if (_httpClientFactory is not null)
            return new ToolHttpClientLease(_httpClientFactory(), ownsClient: false);

        var config = _configService?.Config;
        if (config is { UseProxy: true } && !string.IsNullOrWhiteSpace(config.ProxyAddress))
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                UseProxy = true,
                Proxy = new WebProxy(config.ProxyAddress.Trim())
            };
            return new ToolHttpClientLease(
                ConfigureToolHttpClient(new HttpClient(handler, disposeHandler: true)),
                ownsClient: true);
        }

        return new ToolHttpClientLease(ConfigureToolHttpClient(new HttpClient()), ownsClient: true);
    }

    private sealed class ToolHttpClientLease(HttpClient client, bool ownsClient) : IDisposable
    {
        public HttpClient Client { get; } = client;

        public void Dispose()
        {
            if (ownsClient)
                Client.Dispose();
        }
    }

    private static HttpClient CreateDefaultToolHttpClient()
        => ConfigureToolHttpClient(new HttpClient());

    private static HttpClient ConfigureToolHttpClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromMinutes(5);
        if (client.DefaultRequestHeaders.UserAgent.Count == 0)
            client.DefaultRequestHeaders.UserAgent.ParseAdd(ToolUpdaterUserAgent);
        return client;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 忽略进程清理失败。
        }
    }
}

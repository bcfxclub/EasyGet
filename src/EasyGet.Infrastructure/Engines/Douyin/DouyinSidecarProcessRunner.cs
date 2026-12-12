using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace EasyGet.Services;

internal interface IDouyinSidecarProcessRunner
{
    IAsyncEnumerable<string> RunAsync(
        DouyinSidecarRequest request,
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> RunDiscoveryAsync(
        DouyinSidecarDiscoveryRequest request,
        CancellationToken cancellationToken)
        => throw new NotSupportedException("Douyin sidecar runner does not support discovery requests.");

    IAsyncEnumerable<string> RunSelfTestAsync(CancellationToken cancellationToken)
        => throw new NotSupportedException("Douyin sidecar runner does not support self-test requests.");
}

internal sealed class DouyinSidecarProcessRunner : IDouyinSidecarProcessRunner
{
    private readonly string _pythonExecutablePath;
    private readonly string _scriptPath;

    public DouyinSidecarProcessRunner(
        string pythonExecutablePath = "python",
        string? scriptPath = null)
    {
        _pythonExecutablePath = pythonExecutablePath;
        _scriptPath = scriptPath ?? ResolveDefaultSidecarPath(AppContext.BaseDirectory);
    }

    public async IAsyncEnumerable<string> RunAsync(
        DouyinSidecarRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in RunProcessAsync(CreateProcessStartInfo(request), request.Cookie, cancellationToken))
            yield return line;
    }

    public async IAsyncEnumerable<string> RunDiscoveryAsync(
        DouyinSidecarDiscoveryRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in RunProcessAsync(CreateDiscoveryProcessStartInfo(request), request.Cookie, cancellationToken))
            yield return line;
    }

    public async IAsyncEnumerable<string> RunSelfTestAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in RunProcessAsync(CreateSelfTestProcessStartInfo(), cookie: "", cancellationToken))
            yield return line;
    }

    private async IAsyncEnumerable<string> RunProcessAsync(
        ProcessStartInfo processStartInfo,
        string cookie,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(_scriptPath))
            throw new InvalidOperationException($"Douyin sidecar was not found: {_scriptPath}");

        using var process = Process.Start(processStartInfo)
            ?? throw new InvalidOperationException($"Failed to start Douyin sidecar: {_pythonExecutablePath}");
        using var cancellationRegistration = cancellationToken.Register(() => TryKill(process));

        var stderr = new StringBuilder();
        var stderrTask = ReadLinesAsync(process.StandardError, line => stderr.AppendLine(line), cancellationToken);

        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            yield return line;

        await process.WaitForExitAsync(cancellationToken);
        await stderrTask;

        if (process.ExitCode != 0)
        {
            var stderrText = DouyinSpecialDownloadService.RedactSensitiveText(
                stderr.ToString().Trim(),
                cookie);
            throw new InvalidOperationException(
                !string.IsNullOrWhiteSpace(stderrText)
                    ? stderrText
                    : $"Douyin sidecar exited with code {process.ExitCode}.");
        }
    }

    private ProcessStartInfo CreateProcessStartInfo(DouyinSidecarRequest request)
    {
        var psi = CreateBaseProcessStartInfo();
        AddArgument(psi, "--url", request.Url);
        AddArgument(psi, "--output-dir", request.OutputDirectory);
        AddArgument(psi, "--format", request.Format);
        AddArgument(psi, "--quality", request.Quality);
        AddArgument(psi, "--title", request.Title);
        AddCookieEnvironmentArgument(psi, request.Cookie);
        AddArgument(psi, "--proxy", request.Proxy);
        AddArgument(psi, "--mode", request.Mode);
        AddArgument(psi, "--limit", request.Limit.ToString(CultureInfo.InvariantCulture));
        AddArgument(psi, "--start-time", request.StartTime);
        AddArgument(psi, "--end-time", request.EndTime);
        AddArgument(psi, "--filename-template", request.FilenameTemplate);
        AddArgument(psi, "--folder-template", request.FolderTemplate);
        AddArgument(psi, "--author-dir", request.AuthorDirectoryMode);
        AddArgument(psi, "--thread", request.ThreadCount.ToString(CultureInfo.InvariantCulture));
        AddSwitch(psi, "--download-pinned", request.DownloadPinned);
        AddSwitch(psi, "--no-group-by-mode", !request.GroupByMode);
        AddSwitch(psi, "--include-cover", request.IncludeCover);
        AddSwitch(psi, "--include-avatar", request.IncludeAvatar);
        AddSwitch(psi, "--include-music", request.IncludeMusic);
        AddSwitch(psi, "--include-comments", request.IncludeComments);
        AddSwitch(psi, "--comment-include-replies", request.CommentIncludeReplies);
        AddArgument(psi, "--max-comments", request.MaxComments.ToString(CultureInfo.InvariantCulture));
        AddArgument(psi, "--comment-page-size", request.CommentPageSize.ToString(CultureInfo.InvariantCulture));
        AddSwitch(psi, "--include-json", request.IncludeJson);
        AddSwitch(psi, "--enable-database", request.IncludeDatabase);
        AddSwitch(psi, "--incremental", request.IncrementalDownload);
        AddSwitch(psi, "--browser-fallback", request.EnableBrowserFallback);
        AddArgument(psi, "--live-max-duration-seconds", request.LiveMaxDurationSeconds.ToString(CultureInfo.InvariantCulture));
        AddArgument(psi, "--live-chunk-size", request.LiveChunkSize.ToString(CultureInfo.InvariantCulture));
        AddArgument(psi, "--live-idle-timeout-seconds", request.LiveIdleTimeoutSeconds.ToString(CultureInfo.InvariantCulture));

        return psi;
    }

    private ProcessStartInfo CreateDiscoveryProcessStartInfo(DouyinSidecarDiscoveryRequest request)
    {
        var psi = CreateBaseProcessStartInfo();
        AddArgument(psi, "--output-dir", request.OutputDirectory);
        AddCookieEnvironmentArgument(psi, request.Cookie);
        AddArgument(psi, "--proxy", request.Proxy);

        if (request.Type == DouyinDiscoveryType.HotBoard)
        {
            AddArgument(psi, "--hot-board", Math.Max(0, request.Limit).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            AddArgument(psi, "--search", request.Keyword);
            AddArgument(psi, "--search-max", Math.Max(1, request.SearchMax).ToString(CultureInfo.InvariantCulture));
        }

        return psi;
    }

    private ProcessStartInfo CreateSelfTestProcessStartInfo()
    {
        var psi = CreateBaseProcessStartInfo();
        AddArgument(psi, "--output-dir", Path.GetTempPath());
        psi.ArgumentList.Add("--self-test-imports");
        return psi;
    }

    private ProcessStartInfo CreateBaseProcessStartInfo()
    {
        var runsAsExecutable = IsExecutableSidecar(_scriptPath);
        var psi = new ProcessStartInfo
        {
            FileName = runsAsExecutable ? _scriptPath : _pythonExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment.Remove(DouyinSpecialDownloadService.DouyinCookieEnvironmentVariableName);

        if (!runsAsExecutable)
            psi.ArgumentList.Add(_scriptPath);

        return psi;
    }

    internal static string ResolveDefaultSidecarPath(string baseDirectory)
    {
        var start = new DirectoryInfo(baseDirectory);
        foreach (var directory in EnumerateSelfAndParents(start))
        {
            var toolingScript = Path.Combine(directory.FullName, "tools", "douyin-sidecar", "sidecar.py");
            if (File.Exists(toolingScript))
                return toolingScript;
        }

        foreach (var directory in EnumerateSelfAndParents(start))
        {
            var publishedExecutable = Path.Combine(directory.FullName, "sidecars", "douyin", "EasyGet.DouyinSidecar.exe");
            if (File.Exists(publishedExecutable))
                return publishedExecutable;

            var publishedScript = Path.Combine(directory.FullName, "sidecars", "douyin_sidecar.py");
            if (File.Exists(publishedScript))
                return publishedScript;
        }

        return Path.Combine(baseDirectory, "sidecars", "douyin_sidecar.py");
    }

    private static IEnumerable<DirectoryInfo> EnumerateSelfAndParents(DirectoryInfo? start)
    {
        for (var directory = start; directory is not null; directory = directory.Parent)
            yield return directory;
    }

    private static bool IsExecutableSidecar(string sidecarPath)
        => string.Equals(Path.GetExtension(sidecarPath), ".exe", StringComparison.OrdinalIgnoreCase);

    private static void AddArgument(ProcessStartInfo psi, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        psi.ArgumentList.Add(name);
        psi.ArgumentList.Add(value);
    }

    private static void AddCookieEnvironmentArgument(ProcessStartInfo psi, string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
            return;

        psi.Environment[DouyinSpecialDownloadService.DouyinCookieEnvironmentVariableName] = cookie;
        psi.ArgumentList.Add("--cookie-env");
        psi.ArgumentList.Add(DouyinSpecialDownloadService.DouyinCookieEnvironmentVariableName);
    }

    private static void AddSwitch(ProcessStartInfo psi, string name, bool enabled)
    {
        if (enabled)
            psi.ArgumentList.Add(name);
    }

    private static async Task ReadLinesAsync(
        StreamReader reader,
        Action<string> lineReceived,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
                lineReceived(line);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Debug.WriteLine($"[DouyinSidecar] stderr read failed: {ex.Message}");
        }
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
            // Best effort process cleanup.
        }
    }
}

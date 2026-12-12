using System.Diagnostics;
using System.Text;

namespace EasyGet.Services;

internal sealed record ProcessOutput(string StandardOutput, string StandardError, int ExitCode);

/// <summary>Runs a bounded metadata command or a streaming download with an idle timeout.</summary>
internal static class MediaProcessRunner
{
    private static readonly TimeSpan DefaultDownloadNoOutputTimeout = TimeSpan.FromMinutes(10);

    internal static ProcessStartInfo CreateProcessStartInfo(string fileName, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        return psi;
    }

    internal static async Task<ProcessOutput> RunDownloadProcessAsync(
        string fileName,
        IEnumerable<string> args,
        TimeSpan? noOutputTimeout = null,
        Action<string>? stdoutLineReceived = null,
        Action<string>? stderrLineReceived = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(CreateProcessStartInfo(fileName, args))
            ?? throw new InvalidOperationException($"无法启动命令: {fileName}");

        var idleTimeout = noOutputTimeout ?? DefaultDownloadNoOutputTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void TouchOutput()
        {
            if (idleTimeout > TimeSpan.Zero)
                deadline.CancelAfter(idleTimeout);
        }

        TouchOutput();
        var stdoutTask = ReadProcessLinesAsync(process, process.StandardOutput, stdoutLineReceived, TouchOutput);
        var stderrTask = ReadProcessLinesAsync(process, process.StandardError, stderrLineReceived, TouchOutput);
        try
        {
            await WaitForProcessAndOutputAsync(process, stdoutTask, stderrTask, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileNameWithoutExtension(fileName)} 下载超过 {FormatDuration(idleTimeout)} 没有输出，已终止。");
        }

        return new ProcessOutput("", "", process.ExitCode);
    }

    internal static Task<ProcessOutput> RunProcessAsync(
        string fileName, IEnumerable<string> args, TimeSpan? timeout = null, CancellationToken ct = default)
        => RunProcessAsync(CreateProcessStartInfo(fileName, args), timeout, ct);

    internal static async Task<ProcessOutput> RunProcessAsync(
        ProcessStartInfo startInfo, TimeSpan? timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fileName = startInfo.FileName;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动命令: {fileName}");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await WaitForProcessAndOutputAsync(process, stdoutTask, stderrTask, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileNameWithoutExtension(fileName)} 命令执行超时: {fileName}");
        }

        return new ProcessOutput(await stdoutTask, await stderrTask, process.ExitCode);
    }

    private static async Task WaitForProcessAndOutputAsync(
        Process process, Task stdoutTask, Task stderrTask, CancellationToken ct)
    {
        // Descendants can inherit a pipe and keep it open after the parent exits.
        // Keep the same cancellation/timeout active through the last read.
        var completion = Task.WhenAll(process.WaitForExitAsync(), stdoutTask, stderrTask);
        try
        {
            await completion.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            try
            {
                await completion.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaProcessRunner] process cleanup: {ex.GetType().Name}");
            }
            throw;
        }
    }

    private static async Task ReadProcessLinesAsync(
        Process process, StreamReader reader, Action<string>? lineReceived, Action touchOutput)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                touchOutput();
                try
                {
                    lineReceived?.Invoke(line);
                }
                catch (Exception ex)
                {
                    // Keep consuming the pipe even when a progress/log observer
                    // fails; stopping here can block the child on a full pipe.
                    Debug.WriteLine($"[MediaProcessRunner] process output callback error: {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A broken pipe is an engine failure, unlike an optional UI observer.
            // Stop the writer now instead of waiting for the idle timer.
            TryKill(process);
            throw new IOException("下载进程输出流读取失败。", ex);
        }
    }

    private static string FormatDuration(TimeSpan duration) => duration.TotalMinutes >= 1
            ? $"{duration.TotalMinutes:0.#} 分钟"
            : $"{duration.TotalSeconds:0.#} 秒";

    internal static void TryKill(Process process)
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

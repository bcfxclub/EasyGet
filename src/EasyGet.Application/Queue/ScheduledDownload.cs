using EasyGet.Models;

namespace EasyGet.Services;

internal sealed class ScheduledDownload : IDisposable
{
    private static readonly TimeSpan MaximumScheduleDelay = TimeSpan.FromDays(20);
    private int _disposed;

    public ScheduledDownload(DownloadTask task, DateTimeOffset scheduledStartTimeUtc)
    {
        Task = task;
        ScheduledStartTimeUtc = scheduledStartTimeUtc;
    }

    public DownloadTask Task { get; }
    public DateTimeOffset ScheduledStartTimeUtc { get; }
    public CancellationTokenSource Source { get; } = new();

    public async Task WaitUntilDueAsync()
    {
        var cancellationToken = Source.Token;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = ScheduledStartTimeUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return;

            await System.Threading.Tasks.Task.Delay(
                    remaining > MaximumScheduleDelay ? MaximumScheduleDelay : remaining,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public void Cancel()
    {
        try
        {
            Source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Source.Dispose();
    }
}

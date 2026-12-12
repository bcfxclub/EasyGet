namespace EasyGet.Services;

internal sealed class ScheduledDownload(DownloadTask task, DateTimeOffset scheduledStartTimeUtc) : IDisposable
{
    private static readonly TimeSpan MaximumScheduleDelay = TimeSpan.FromDays(20);
    private int _disposed;

    public DownloadTask Task { get; } = task;
    public DateTimeOffset ScheduledStartTimeUtc { get; } = scheduledStartTimeUtc;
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

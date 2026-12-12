using System.Threading.Channels;

namespace EasyGet.Services;

/// <summary>Bounds pending metadata requests independently from the download concurrency limit.</summary>
internal sealed class MetadataQueue(Func<DownloadAttempt, Task> resolve, Action<DownloadAttempt, string> onError) : IDisposable
{
    private const int WorkerCount = 4;
    private readonly Channel<DownloadAttempt> _channel = Channel.CreateBounded<DownloadAttempt>(128);
    private int _started;

    public async Task SubmitAsync(DownloadAttempt attempt)
    {
        try
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
                for (int i = 0; i < WorkerCount; i++)
                    _ = Task.Run(ProcessAsync);
            await _channel.Writer.WriteAsync(attempt, attempt.Token);
        }
        catch (Exception)
        {
            onError(attempt, "加入解析队列失败，请重试");
        }
    }

    private async Task ProcessAsync()
    {
        await foreach (var attempt in _channel.Reader.ReadAllAsync())
        {
            try
            {
                await resolve(attempt);
            }
            catch (Exception)
            {
                onError(attempt, "解析失败，请检查链接、网络或登录状态后重试");
            }
        }
    }

    public void Dispose() => _channel.Writer.TryComplete();
}

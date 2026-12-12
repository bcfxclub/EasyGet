using System.Threading.Channels;

namespace EasyGet.Services;

/// <summary>Bounds pending metadata requests independently from the download concurrency limit.</summary>
internal sealed class MetadataQueue : IDisposable
{
    private const int WorkerCount = 4;
    private readonly Channel<DownloadAttempt> _channel = Channel.CreateBounded<DownloadAttempt>(128);
    private readonly Func<DownloadAttempt, Task> _resolve;
    private readonly Action<DownloadAttempt, string> _onError;
    private readonly Task[] _workers;

    public MetadataQueue(Func<DownloadAttempt, Task> resolve, Action<DownloadAttempt, string> onError)
    {
        _resolve = resolve;
        _onError = onError;
        _workers = Enumerable.Range(0, WorkerCount).Select(_ => Task.Run(ProcessAsync)).ToArray();
    }

    public async Task SubmitAsync(DownloadAttempt attempt)
    {
        try
        {
            await _channel.Writer.WriteAsync(attempt, attempt.Token);
        }
        catch (Exception)
        {
            _onError(attempt, "加入解析队列失败，请重试");
        }
    }

    private async Task ProcessAsync()
    {
        await foreach (var attempt in _channel.Reader.ReadAllAsync())
        {
            try
            {
                await _resolve(attempt);
            }
            catch (Exception)
            {
                _onError(attempt, "解析失败，请检查链接、网络或登录状态后重试");
            }
        }
    }

    public void Dispose() => _channel.Writer.TryComplete();
}

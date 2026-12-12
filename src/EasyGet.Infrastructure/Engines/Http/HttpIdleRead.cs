using System.IO;

namespace EasyGet.Services;

internal static class HttpIdleRead
{
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);

    internal static ValueTask<int> ReadAsync(
        Stream source,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
        => ReadAsync(source, buffer, DefaultIdleTimeout, cancellationToken);

    internal static async ValueTask<int> ReadAsync(
        Stream source,
        Memory<byte> buffer,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var reader = new Session(source, cancellationToken, idleTimeout);
        return await reader.ReadAsync(buffer).ConfigureAwait(false);
    }

    /// <summary>单个顺序读取流共享计时器，磁盘写入和进度回调不计入空闲时间。</summary>
    internal sealed class Session : IDisposable
    {
        private readonly Stream _source;
        private readonly CancellationToken _cancellationToken;
        private readonly TimeSpan _idleTimeout;
        private readonly CancellationTokenSource _timeout;

        internal Session(Stream source, CancellationToken cancellationToken, TimeSpan? idleTimeout = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
            if (_idleTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(idleTimeout));
            _source = source;
            _cancellationToken = cancellationToken;
            _timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        internal async ValueTask<int> ReadAsync(Memory<byte> buffer)
        {
            _timeout.CancelAfter(_idleTimeout);
            try
            {
                return await _source.ReadAsync(buffer, _timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"下载超过 {FormatIdleTimeout(_idleTimeout)} 没有收到数据。");
            }
            finally
            {
                _timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose() => _timeout.Dispose();
    }

    private static string FormatIdleTimeout(TimeSpan idleTimeout)
        => idleTimeout.TotalSeconds >= 1
            ? $"{idleTimeout.TotalSeconds:0} 秒"
            : $"{idleTimeout.TotalMilliseconds:0} 毫秒";
}

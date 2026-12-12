using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace EasyGet.Services;

/// <summary>HTTP 流式复制。严格范围在取够字节后停止，普通下载读到 EOF 并校验长度上限。</summary>
internal static class HttpTransferStream
{
    internal static async Task<long> CopyAsync(
        Stream source, Stream output, int bufferSize, CancellationToken ct,
        Action<int>? onBytesRead = null, long skip = 0, long? remaining = null, long? maxBytes = null,
        IncrementalHash? contentHash = null)
    {
        long written = 0;
        using var reader = new HttpIdleRead.Session(source, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (remaining != 0)
            {
                var count = (int)Math.Min(bufferSize, skip > 0 ? skip : remaining ?? bufferSize);
                var read = await reader.ReadAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
                if (read == 0)
                {
                    if (skip > 0 || remaining > 0)
                        throw new EndOfStreamException("M3U8 分片提前结束，未能读取完整字节范围。");
                    break;
                }

                if (skip > 0)
                {
                    skip -= read;
                    continue;
                }

                if (maxBytes.HasValue && read > maxBytes - written)
                    throw new InvalidDataException("服务器返回的资源长度超过预期。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                contentHash?.AppendData(buffer, 0, read);
                remaining -= read;
                written += read;
                onBytesRead?.Invoke(read);
            }
            return written;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

}

/// <summary>按实际写入字节节流报告，续传时速度不包含已在磁盘上的字节。</summary>
internal sealed class TransferProgress(long offset, IProgress<DownloadProgress>? progress,
    int intervalMs = 150, int byteInterval = 0)
{
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private long _lastBytes = offset;
    private long _lastMs;
    private long _startOffset = offset;

    internal long Downloaded { get; private set; } = offset;
    internal long Total { get; set; }

    internal void Restart() => Downloaded = _lastBytes = _startOffset = 0;

    internal void Add(int count)
    {
        Downloaded += count;
        if (progress != null && (Downloaded == Total || _timer.ElapsedMilliseconds - _lastMs >= intervalMs ||
            (byteInterval > 0 && (_lastBytes == _startOffset || Downloaded - _lastBytes >= byteInterval))))
            Report();
    }

    internal void Report()
    {
        if (progress == null || Downloaded == _lastBytes)
            return;

        _lastMs = _timer.ElapsedMilliseconds;
        _lastBytes = Downloaded;
        var speed = (Downloaded - _startOffset) / Math.Max(0.001, _timer.Elapsed.TotalSeconds);
        progress.Report(new DownloadProgress
        {
            Percent = Total > 0 ? Math.Min(99.9, 100d * Downloaded / Total) : 0,
            Downloaded = Downloaded, Total = Total, Speed = speed,
            Eta = speed > 0 && Total > Downloaded ? (Total - Downloaded) / speed : 0
        });
    }
}

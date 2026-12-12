using System.Security.Cryptography;
using System.Text;

namespace EasyGet.Services;

/// <summary>Transfers installer and tool assets with one pooled buffer and one idle timer per stream.</summary>
internal static class HttpAssetTransfer
{
    private const int BufferSize = 81920;

    public static async Task SaveAsync(HttpContent content, string path, string label,
        long? expectedSize, Action<double>? report, CancellationToken ct, string? expectedSha256 = null)
    {
        long downloaded = 0;
        void Report(int count)
        {
            downloaded += count;
            if (expectedSize is > 0)
                report?.Invoke(downloaded * 100d / expectedSize.Value);
        }

        using var hash = expectedSha256 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = await content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        long actual;
        try
        {
            actual = await HttpTransferStream.CopyAsync(source, target, BufferSize, ct,
                report is null ? null : Report, maxBytes: expectedSize, contentHash: hash);
        }
        catch (TimeoutException ex)
        {
            throw new IOException(ex.Message, ex);
        }
        catch (InvalidDataException ex) when (expectedSize.HasValue)
        {
            throw new IOException($"{label}大小超过清单声明或服务器声明的 {expectedSize} 字节。", ex);
        }
        if (expectedSize.HasValue && expectedSize.Value != actual)
            throw new IOException($"{label}下载不完整：已下载 {actual} / {expectedSize} 字节。");
        if (hash is not null)
        {
            var digest = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(digest, expectedSha256, StringComparison.Ordinal))
                throw new InvalidDataException($"{label} SHA-256 校验失败：实际 {digest} / 清单 {expectedSha256}。");
        }
        await target.FlushAsync(ct);
    }

    public static async Task<string> ReadTextAsync(HttpContent content, int limit, CancellationToken token)
    {
        const string message = "更新清单体积异常，已拒绝读取。";
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException(message);

        await using var source = await content.ReadAsStreamAsync(token);
        using var target = new MemoryStream();
        try
        {
            await HttpTransferStream.CopyAsync(source, target, 4096, token, maxBytes: limit);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(message, ex);
        }
        return Encoding.UTF8.GetString(target.GetBuffer(), 0, checked((int)target.Length));
    }
}

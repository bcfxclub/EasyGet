using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public class HttpTransferTests
{
    [Fact]
    public async Task SharedStream_HashesOnlyCommittedBytesAndStopsAtRangeBoundary()
    {
        using var source = new MemoryStream("beforepayloadtail"u8.ToArray());
        using var output = new MemoryStream();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var reported = 0;
        var written = await HttpTransferStream.CopyAsync(source, output, 3, default,
            count => reported += count, skip: 6, remaining: 7, contentHash: hash);

        Assert.Equal(7, written);
        Assert.Equal(written, reported);
        Assert.Equal(13, source.Position);
        Assert.Equal("payload"u8.ToArray(), output.ToArray());
        Assert.Equal(SHA256.HashData("payload"u8), hash.GetHashAndReset());
    }

    [Fact]
    public async Task SharedStream_DoesNotCommitBytesBeyondDeclaredLength()
    {
        using var source = new MemoryStream("oversize"u8.ToArray());
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            HttpTransferStream.CopyAsync(source, output, 4, default, maxBytes: 5));
        Assert.Equal("over"u8.ToArray(), output.ToArray());
    }

    [Fact]
    public async Task Resource_ResumesInterruptedDownloadWithStrongValidator()
    {
        using var root = new TestDirectory();
        var bytes = new byte[1024 * 1024];
        new Random(42).NextBytes(bytes);
        var split = 3 * bytes.Length / 4;
        await using var server = new Server((request, attempt) =>
        {
            if (attempt == 1)
                return new Response(bytes[..split], Headers: "ETag: \"v1\"", Length: bytes.Length);
            return request.Contains($"Range: bytes={split}-", StringComparison.OrdinalIgnoreCase)
                ? new Response(bytes[split..], "206 Partial Content",
                    $"ETag: \"v1\"\r\nContent-Range: bytes {split}-{bytes.Length - 1}/{bytes.Length}")
                : new Response(bytes, Headers: "ETag: \"v1\"");
        });
        var task = CreateTask(root, server);
        var progress = new Recorder();

        await new HttpResourceDownloadService(new ConfigService(root.Path("config")))
            .DownloadAsync(task, progress);

        var requests = server.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(bytes.Length, server.BytesSent);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(task.OutputFilePath));
        Assert.Contains($"Range: bytes={split}-", requests[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("If-Range: \"v1\"", requests[1], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes.Length, progress.Reports.Last().Downloaded);
        Assert.True(progress.Reports.Last().Speed > 0);
        Assert.Single(Directory.GetFiles(task.OutputDirectory));
    }

    [Theory]
    [InlineData("W/\"v1\"", false)]
    [InlineData("\"v1\"", true)]
    public async Task Resource_FullResponseAlwaysReplacesOldPrefix(string tag, bool shouldResume)
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, attempt) => attempt == 1
            ? new Response("old"u8.ToArray(), Headers: $"ETag: {tag}", Length: 8)
            : new Response("new-data"u8.ToArray(), Headers: "ETag: \"v2\""));
        var task = CreateTask(root, server);

        await new HttpResourceDownloadService(new ConfigService(root.Path("config"))).DownloadAsync(task);

        Assert.Equal(shouldResume, server.Requests.Last().Contains("Range: bytes=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("new-data", await File.ReadAllTextAsync(task.OutputFilePath));
    }

    [Theory]
    [InlineData("ETag: \"v2\"\r\nContent-Range: bytes 3-7/8")]
    [InlineData("ETag: \"v1\"\r\nContent-Range: bytes 2-6/8")]
    [InlineData("ETag: \"v1\"\r\nContent-Range: bytes 3-7/9")]
    public async Task Resource_InvalidResumeTriggersCleanDownload(string headers)
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, attempt) => attempt switch
        {
            1 => new Response("old"u8.ToArray(), Headers: "ETag: \"v1\"", Length: 8),
            2 => new Response("wrong"u8.ToArray(), "206 Partial Content", headers),
            _ => new Response("new-data"u8.ToArray())
        });
        var task = CreateTask(root, server);

        await new HttpResourceDownloadService(new ConfigService(root.Path("config"))).DownloadAsync(task);

        Assert.Equal(3, server.Requests.Count);
        Assert.DoesNotContain("Range:", server.Requests.Last(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("new-data", await File.ReadAllTextAsync(task.OutputFilePath));
    }

    [Theory]
    [InlineData("403 Forbidden", "")]
    [InlineData("429 Too Many Requests", "Retry-After: 120")]
    [InlineData("206 Partial Content", "Content-Range: bytes 0-3/10")]
    public async Task Resource_DoesNotRepeatPermanentErrorsOrPublishPartialContent(string status, string headers)
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, _) => new Response("body"u8.ToArray(), status, headers));
        var task = CreateTask(root, server);

        await Assert.ThrowsAsync<IOException>(() =>
            new HttpResourceDownloadService(new ConfigService(root.Path("config"))).DownloadAsync(task));

        Assert.Single(server.Requests);
        Assert.Equal(DownloadStatus.Failed, task.Status);
        Assert.Empty(Directory.GetFiles(task.OutputDirectory));
    }

    [Fact]
    public async Task Resource_CancelDuringRetryAfterCleansPartialFile()
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, attempt) => attempt == 1
            ? new Response("old"u8.ToArray(), Length: 100)
            : new Response([], "503 Service Unavailable", "Retry-After: 30"));
        var task = CreateTask(root, server);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var service = new HttpResourceDownloadService(new ConfigService(root.Path("config")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadAsync(task, logCallback: _ =>
            {
                if (server.Requests.Count == 2)
                    cancellation.Cancel();
            }, ct: cancellation.Token));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(DownloadStatus.Cancelled, task.Status);
        Assert.Empty(Directory.GetFiles(task.OutputDirectory));
    }

    [Fact]
    public async Task Hls_RedirectedManifestUsesFinalBaseUriAndStopsAtEndOfIgnoredRange()
    {
        using var root = new TestDirectory();
        await using var server = new Server((request, _) => request.Split(' ')[1] switch
        {
            "/index.m3u8?token=private" => new Response([], "302 Found", "Location: /cdn/index.m3u8"),
            "/cdn/index.m3u8" => new Response("#EXTM3U\n#EXT-X-BYTERANGE:4@3\nfile.ts\n"u8.ToArray()),
            // 模拟忽略 Range 的服务端。完整文件很大，取够字节后不需要等待剩余内容。
            "/cdn/file.ts" => new Response("abcdata"u8.ToArray(), Length: 10_000_000),
            _ => new Response([], "404 Not Found")
        });
        var task = CreateTask(root, server, hls: true);
        var log = new ConcurrentQueue<string>();
        await Hls(root).DownloadAsync(task, logCallback: log.Enqueue);

        Assert.Contains("Range: bytes=3-6", server.Requests.Last(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("data", await File.ReadAllTextAsync(task.OutputFilePath));
        Assert.DoesNotContain(log, line => line.Contains("token=private", StringComparison.Ordinal));
        Assert.Equal(task.OutputFilePath, Assert.Single(task.OutputFilePaths));
    }

    [Theory]
    [InlineData("206 Partial Content", "Content-Range: bytes 2-5/10")]
    [InlineData("206 Partial Content", "")]
    [InlineData("200 OK", "Content-Type: text/html")]
    [InlineData("403 Forbidden", "")]
    public async Task Hls_InvalidResponseFailsWithoutRetryStormOrOutput(string status, string headers)
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, attempt) => attempt == 1
            ? new Response("#EXTM3U\n#EXT-X-BYTERANGE:4@3\nfile.ts\n"u8.ToArray())
            : new Response("body"u8.ToArray(), status, headers));
        var task = CreateTask(root, server, hls: true);

        await Assert.ThrowsAnyAsync<Exception>(() => Hls(root).DownloadAsync(task));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(DownloadStatus.Failed, task.Status);
        Assert.Empty(Directory.GetFileSystemEntries(task.OutputDirectory));
    }

    [Fact]
    public async Task Hls_SharedKeyAndRangedSegmentsProduceOrderedPlaintext()
    {
        using var root = new TestDirectory();
        using var aes = Aes.Create();
        aes.Key = new byte[16];
        var segments = Enumerable.Range(0, 6)
            .Select(index => aes.EncryptCbc(Encoding.UTF8.GetBytes($"data{index}"), new byte[16])).ToArray();
        var playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\",IV=0x0\n"
            + string.Concat(Enumerable.Range(0, 6).Select(index => $"#EXT-X-BYTERANGE:16@1\n{index}.ts\n"));
        await using var server = new Server((request, _) => request.Split(' ')[1] switch
        {
            "/index.m3u8?token=private" => new Response(Encoding.UTF8.GetBytes(playlist)),
            "/key" => new Response(aes.Key),
            var path => new Response(segments[path[1] - '0'], "206 Partial Content", "Content-Range: bytes 1-16/17")
        });
        var task = CreateTask(root, server, hls: true);
        await Hls(root).DownloadAsync(task);

        Assert.Single(server.Requests, request => request.StartsWith("GET /key ", StringComparison.Ordinal));
        Assert.Equal("data0data1data2data3data4data5", await File.ReadAllTextAsync(task.OutputFilePath));
    }

    [Fact]
    public async Task Hls_RetryDoesNotIncludeDiscardedBytesInFinalProgress()
    {
        using var root = new TestDirectory();
        await using var server = new Server((_, attempt) => attempt switch
        {
            1 => new Response("#EXTM3U\nfile.ts\n"u8.ToArray()),
            2 => new Response("bad"u8.ToArray(), Length: 6),
            _ => new Response("result"u8.ToArray())
        });
        var task = CreateTask(root, server, hls: true);
        var progress = new Recorder();

        await Hls(root).DownloadAsync(task, progress);

        Assert.Equal(3, server.Requests.Count);
        Assert.Equal("result", await File.ReadAllTextAsync(task.OutputFilePath));
        Assert.Equal(6, progress.Reports.Last().Downloaded);
    }

    [Fact]
    public async Task IdleTimeout_DoesNotCountTimeSpentBetweenReads()
    {
        await using var stream = new MemoryStream([1, 2]);
        using var reader = new HttpIdleRead.Session(stream, CancellationToken.None, TimeSpan.FromMilliseconds(50));
        var buffer = new byte[1];
        Assert.Equal(1, await reader.ReadAsync(buffer));
        await Task.Delay(100);
        Assert.Equal(1, await reader.ReadAsync(buffer));
        Assert.Equal(2, buffer[0]);
    }

    private static DownloadTask CreateTask(TestDirectory root, Server server, bool hls = false) => new()
    {
        OutputDirectory = root.Path("output"),
        Title = "file",
        Url = server.BaseUrl + (hls ? "index.m3u8?token=private" : "file.zip")
    };

    private static M3u8DownloadService Hls(TestDirectory root)
        => new(new ConfigService(root.Path("config")), new EnvironmentService());

    private sealed class Recorder : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Reports { get; } = [];
        public void Report(DownloadProgress value) => Reports.Add(value);
    }

    private sealed record Response(byte[] Body, string Status = "200 OK", string Headers = "", int? Length = null);

    // 原始 HTTP 服务器可复现 Content-Length 已声明但传输中断的情形。
    private sealed class Server : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _run;
        public string BaseUrl { get; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public int BytesSent { get; private set; }

        public Server(Func<string, int, Response> respond)
        {
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _run = ServeAsync(respond, _stop.Token);
        }

        private async Task ServeAsync(Func<string, int, Response> respond, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var request = new StringBuilder();
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
                    request.AppendLine(line);
                var raw = request.ToString();
                Requests.Enqueue(raw);
                var response = respond(raw, Requests.Count);
                var headers = $"HTTP/1.1 {response.Status}\r\nConnection: close\r\n"
                    + $"Content-Length: {response.Length ?? response.Body.Length}\r\n"
                    + (response.Headers.Length > 0 ? response.Headers + "\r\n" : "") + "\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                BytesSent += response.Body.Length;
                await stream.WriteAsync(response.Body, ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _run; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}

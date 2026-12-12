using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public class M3u8DownloadServiceTests
{
    [Theory]
    [InlineData("http://example.com/video.m3u8")]
    [InlineData("https://example.com/playlist.m3n8")]
    [InlineData("https://example.com/path/video.m3u8?auth=token123")]
    [InlineData("https://example.com/path/video.m3u8#t=12")]
    public void IsM3u8Url_ReturnsTrueForM3u8Urls(string url)
    {
        Assert.True(M3u8DownloadService.IsM3u8Url(url));
    }

    [Theory]
    [InlineData("http://example.com/video.mp4")]
    [InlineData("https://example.com/video.mkv?format=m3u8_fallback")]
    [InlineData("https://example.com/some.m3u8/stream")]
    [InlineData("https://site/play?src=https://cdn/index.m3u8")]
    [InlineData("")]
    [InlineData("   ")]
    public void IsM3u8Url_ReturnsFalseForOtherUrls(string url)
    {
        Assert.False(M3u8DownloadService.IsM3u8Url(url));
    }

    [Fact]
    public void ParseSegments_CorrectlyResolvesRelativeUrls()
    {
        const string m3u8Url = "https://example.com/path/index.m3u8";
        const string m3u8Content = """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:10
            #EXTINF:10.0,
            segment0.ts
            #EXTINF:10.0,
            /absolute/segment1.ts
            #EXTINF:9.8,
            https://otherdomain.com/segment2.ts
            """;

        var segments = HlsPlaylistParser.ParseSegments(m3u8Content, m3u8Url);

        Assert.Equal(3, segments.Count);
        Assert.Equal("https://example.com/path/segment0.ts", segments[0]);
        Assert.Equal("https://example.com/absolute/segment1.ts", segments[1]);
        Assert.Equal("https://otherdomain.com/segment2.ts", segments[2]);
    }

    [Fact]
    public void ParseSegments_ThrowsNotSupportedExceptionForEncryptedStreams()
    {
        const string m3u8Url = "https://example.com/path/index.m3u8";
        const string m3u8Content = """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-KEY:METHOD=AES-128,URI="key.key"
            #EXTINF:10.0,
            segment0.ts
            """;

        var ex = Assert.Throws<NotSupportedException>(() =>
            HlsPlaylistParser.ParseSegments(m3u8Content, m3u8Url));

        Assert.Contains("被加密", ex.Message);
    }

    [Fact]
    public void ParseSegments_RejectsMasterPlaylistInsteadOfTreatingVariantsAsSegments()
    {
        const string m3u8Url = "https://example.com/path/master.m3u8";
        const string m3u8Content = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
            low/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2400000,RESOLUTION=1920x1080
            high/index.m3u8
            """;

        var exception = Assert.Throws<NotSupportedException>(() =>
            HlsPlaylistParser.ParseSegments(m3u8Content, m3u8Url));

        Assert.Contains("主播放列表", exception.Message, StringComparison.Ordinal);
        Assert.Contains("媒体播放列表", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseSegments_ThrowsNotSupportedExceptionWhenContentIsNotAPlaylist()
    {
        const string m3u8Url = "https://example.com/path/index.m3u8";
        const string html = """
            <!DOCTYPE html>
            <html><body>not a playlist</body></html>
            """;

        var exception = Assert.Throws<NotSupportedException>(() =>
            HlsPlaylistParser.ParseSegments(html, m3u8Url));

        Assert.Contains("不是有效的 M3U8 播放列表", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseSegments_AcceptsBomAndLeadingWhitespaceBeforeExtM3u()
    {
        const string m3u8Url = "https://example.com/path/index.m3u8";
        var m3u8Content = "\uFEFF  \r\n#EXTM3U\n#EXTINF:10.0,\nsegment0.ts\n";

        var segments = HlsPlaylistParser.ParseSegments(m3u8Content, m3u8Url);

        Assert.Equal(["https://example.com/path/segment0.ts"], segments);
    }

    [Fact]
    public void ParseMediaPlaylist_TracksAesKeyInitSegmentAndByteRanges()
    {
        const string m3u8Url = "https://example.com/video/index.m3u8";
        const string content = """
            #EXTM3U
            #EXT-X-MEDIA-SEQUENCE:42
            #EXT-X-KEY:METHOD=AES-128,URI="../keys/key.bin"
            #EXT-X-MAP:URI="init.mp4"
            #EXTINF:4,
            #EXT-X-BYTERANGE:16@0
            media.mp4
            #EXTINF:4,
            #EXT-X-BYTERANGE:16
            media.mp4
            """;

        var playlist = HlsPlaylistParser.ParseMediaPlaylist(content, m3u8Url);

        Assert.Equal("https://example.com/video/init.mp4", playlist.InitializationSegment!.Url);
        Assert.Equal("https://example.com/keys/key.bin", playlist.Segments[0].KeyUrl);
        Assert.Equal(42, playlist.Segments[0].SequenceNumber);
        Assert.Equal(43, playlist.Segments[1].SequenceNumber);
        Assert.Equal(16, playlist.Segments[0].RangeLength);
        Assert.Equal(0, playlist.Segments[0].RangeOffset);
        Assert.Equal(16, playlist.Segments[1].RangeOffset);
        Assert.Equal(16, playlist.Segments[1].RangeLength);
    }

    [Fact]
    public async Task DownloadAsync_FollowsHighestBandwidthMasterPlaylistVariant()
    {
        using var root = new TestDirectory();
        using var server = new MasterPlaylistDownloadServer();
        var config = new ConfigService(root.Path("config"));
        var service = new M3u8DownloadService(config, new EnvironmentService());
        var task = new DownloadTask
        {
            Url = server.MasterUrl,
            Title = "最高码率测试",
            OutputDirectory = root.Path("downloads")
        };

        await service.DownloadAsync(task);

        Assert.Equal(DownloadStatus.Completed, task.Status);
        Assert.Equal("high-quality", File.ReadAllText(task.OutputFilePath));
        Assert.EndsWith(".ts", task.OutputFilePath);
        Assert.Equal("ts", task.Format);
        Assert.Contains("/high/index.m3u8", server.RequestedPaths);
        Assert.DoesNotContain("/low/index.m3u8", server.RequestedPaths);
    }

    [Fact]
    public async Task MergeWithInitializationSegmentPreservesOrderAndCleansOnlyTemporaryFiles()
    {
        using var root = new TestDirectory();
        var output = root.Path("movie.mp4");
        var playlist = HlsPlaylistParser.ParseMediaPlaylist(
            "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\na.m4s\nb.m4s\n", "https://example.test/list.m3u8");
        using (var files = new HlsWorkingFiles(root.DirectoryPath))
        {
            Directory.CreateDirectory(files.SegmentDirectory);
            File.WriteAllBytes(files.InitializationPath, "0000ftyp"u8.ToArray());
            File.WriteAllBytes(files.SegmentPath(1), "second"u8.ToArray());
            File.WriteAllBytes(files.SegmentPath(0), "first"u8.ToArray());
            File.WriteAllText(files.MuxedOutputPath, "not promoted");
            await HlsSegmentMerger.ConcatenateAsync(files, playlist, [], null, default);
            var saved = await HlsSegmentMerger.SaveAsync(files, playlist.Segments[0].Url, output, null, null, default);
            Assert.Equal(output, saved);
        }

        Assert.Equal("0000ftypfirstsecond", File.ReadAllText(output));
        Assert.Equal(output, Assert.Single(Directory.EnumerateFileSystemEntries(root.DirectoryPath)));
    }

    [Fact]
    public async Task FallbackPreservesExistingTransportStreamAndUsesNumberedPath()
    {
        using var root = new TestDirectory();
        using var files = new HlsWorkingFiles(root.DirectoryPath);
        var existing = root.Path("movie.ts");
        File.WriteAllText(existing, "existing");
        File.WriteAllText(files.TransportStreamPath, "new stream");

        var saved = await HlsSegmentMerger.SaveAsync(
            files, "https://example.test/part.ts", root.Path("movie.mp4"), null, null, default);

        Assert.Equal(root.Path("movie (2).ts"), saved);
        Assert.Equal("existing", File.ReadAllText(existing));
        Assert.Equal("new stream", File.ReadAllText(saved));
    }

    [Fact]
    public void ByteRanges_ReuseOnlyIdenticalUrlsAndPreserveSignedQueryCase()
    {
        const string manifest = """
            #EXTM3U
            #EXT-X-BYTERANGE:4@0
            file.ts?sig=A
            #EXT-X-BYTERANGE:4
            file.ts?sig=A
            #EXT-X-BYTERANGE:4@0
            file.ts?sig=a
            """;
        var ranges = HlsPlaylistParser.ParseMediaPlaylist(manifest, "https://example.test/index.m3u8").Segments;
        Assert.Same(ranges[0].Url, ranges[1].Url);
        Assert.Equal(4, ranges[1].RangeOffset);
        Assert.Equal("https://example.test/file.ts?sig=a", ranges[2].Url);
        Assert.NotEqual(ranges[1].Url, ranges[2].Url);
    }

    [Fact]
    public async Task SegmentWorkers_TerminalErrorCancelsAndDrainsSiblingsWithoutMaskingFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            HlsSegmentDownloader.DownloadSegmentsWithWorkersAsync(new[] { 0, 1 }, 2, async (index, _, token) =>
            {
                if (index == 0)
                {
                    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new InvalidDataException("invalid range");
                }
                started.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
                finally { drained = token.IsCancellationRequested; }
                return true;
            }, null, default));

        Assert.True(drained);
        Assert.Equal("invalid range", error.Message);
    }

    [Theory]
    [InlineData("#EXT-X-BYTERANGE:4\nnew.ts")]
    [InlineData("#EXT-X-BYTERANGE:9223372036854775807@1\npart.ts")]
    [InlineData("#EXT-X-BYTERANGE:5@-1\npart.ts")]
    public void ParseMediaPlaylist_RejectsMissingOrOverflowedRanges(string tail)
        => Assert.Throws<NotSupportedException>(() => HlsPlaylistParser.ParseMediaPlaylist(
            "#EXTM3U\n#EXT-X-BYTERANGE:5@3\npart.ts\n" + tail, "https://example.test/index.m3u8"));

    [Fact]
    public void UnmuxedHlsVideoUsesTheContainerSignatureRatherThanTheFileName()
    {
        using var root = new TestDirectory();
        var path = root.Path("merged.ts");
        File.WriteAllBytes(path, [0, 0, 0, 24, 102, 116, 121, 112, 105, 115, 111, 109]);
        Assert.Equal(".mp4", HlsSegmentMerger.GetUnmuxedExtension(path, "https://example.org/a.ts"));
        File.WriteAllBytes(path, [71, 1, 2, 3, 4, 5, 6, 7]);
        Assert.Equal(".ts", HlsSegmentMerger.GetUnmuxedExtension(path, "https://example.org/a.mp4"));
    }

    [Fact]
    public void DecryptAes128_RemovesHlsPkcs7Padding()
    {
        var key = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var iv = Enumerable.Range(16, 16).Select(value => (byte)value).ToArray();
        var plaintext = Encoding.ASCII.GetBytes("HLS segment payload");
        byte[] ciphertext;
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;
            using var encryptor = aes.CreateEncryptor();
            ciphertext = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
        }

        var decrypted = HlsSegmentCrypto.DecryptAes128(ciphertext, key, iv);

        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void ParseSegments_StreamsLinesWithoutSplittingPlaylistSnapshot()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "Hls", "HlsPlaylistParser.cs")));

        Assert.Contains("playlist.AsSpan().EnumerateLines()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("playlist.AsSpan().EnumerateLines().ToList()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("m3u8Content.Split(new[] { '\\r', '\\n' }, StringSplitOptions.RemoveEmptyEntries)", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(8, 16)]
    [InlineData(16, 16)]
    [InlineData(24, 24)]
    [InlineData(99, 32)]
    public void ResolveSegmentConcurrency_KeepsExistingDefaultUnlessConfiguredHigher(int configuredFragments, int expected)
    {
        Assert.Equal(expected, HlsSegmentDownloader.ResolveSegmentConcurrency(configuredFragments));
    }

    [Theory]
    [InlineData(8, 3, 16)]
    [InlineData(24, 6, 24)]
    [InlineData(8, 8, 4)]
    [InlineData(24, 12, 4)]
    public void ResolveSegmentConcurrency_HighTaskConcurrencyUsesSharedConnectionBudget(
        int configuredFragments,
        int maxConcurrentDownloads,
        int expected)
    {
        Assert.Equal(
            expected,
            HlsSegmentDownloader.ResolveSegmentConcurrency(
                configuredFragments,
                maxConcurrentDownloads));
    }

    [Fact]
    public void CreateWorkingPaths_UsesUniqueFilesForConcurrentDownloads()
    {
        var outputDirectory = Path.Combine(Path.GetTempPath(), "easyget-m3u8-output");

        using var first = new HlsWorkingFiles(outputDirectory);
        using var second = new HlsWorkingFiles(outputDirectory);

        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.NotEqual(first.SegmentDirectory, second.SegmentDirectory);
        Assert.NotEqual(first.TransportStreamPath, second.TransportStreamPath);
        Assert.NotEqual(first.MuxedOutputPath, second.MuxedOutputPath);
        Assert.Equal(outputDirectory, Path.GetDirectoryName(first.SegmentDirectory));
        Assert.Equal(outputDirectory, Path.GetDirectoryName(first.TransportStreamPath));
        Assert.Equal(outputDirectory, Path.GetDirectoryName(first.MuxedOutputPath));
    }

    [Fact]
    public async Task OutputPathReservation_ConcurrentSameNamesUseNumberedSuffixes()
    {
        using var root = new TestDirectory();
        var reservations = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => DownloadOutputPathReservation.Reserve(
                root.DirectoryPath,
                "Friendly title.mp4"))));

        try
        {
            var paths = reservations
                .Select(reservation => reservation.Path)
                .Order(StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(8, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains(root.Path("Friendly title.mp4"), paths);
            foreach (var suffix in Enumerable.Range(2, 7))
                Assert.Contains(root.Path($"Friendly title ({suffix}).mp4"), paths);
        }
        finally
        {
            foreach (var reservation in reservations)
                reservation.Dispose();
        }
    }

    [Fact]
    public void OutputPathReservation_SkipsExistingFileWithoutOverwritingIt()
    {
        using var root = new TestDirectory();
        var existingPath = root.Path("video.mp4");
        File.WriteAllText(existingPath, "existing output");

        using var reservation = DownloadOutputPathReservation.Reserve(
            root.DirectoryPath,
            "video.mp4");

        Assert.Equal(root.Path("video (2).mp4"), reservation.Path);
        Assert.Equal("existing output", File.ReadAllText(existingPath));
    }

    [Fact]
    public void OutputPathReservation_DisposeReleasesUnwrittenPath()
    {
        using var root = new TestDirectory();
        var first = DownloadOutputPathReservation.Reserve(
            root.DirectoryPath,
            "video.mp4");
        var reservedPath = first.Path;

        first.Dispose();
        using var replacement = DownloadOutputPathReservation.Reserve(
            root.DirectoryPath,
            "video.mp4");

        Assert.Equal(reservedPath, replacement.Path);
    }

    [Fact]
    public void EnsureSegmentsReadyForMerge_RejectsPermanentlyFailedSegments()
    {
        using var root = new TestDirectory();
        var segmentDirectory = root.Path("segments");
        Directory.CreateDirectory(segmentDirectory);
        for (var index = 0; index < 3; index++)
            File.WriteAllBytes(Path.Combine(segmentDirectory, $"{index:D4}.ts"), [1, 2, 3]);

        var exception = Assert.Throws<IOException>(() =>
            HlsSegmentMerger.EnsureSegmentsReadyForMerge(
                segmentDirectory,
                totalSegments: 3,
                failedIndices: [1]));

        Assert.Contains("索引: 1", exception.Message, StringComparison.Ordinal);
        Assert.Contains("停止合并", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureSegmentsReadyForMerge_RejectsMissingAndEmptySegmentFiles()
    {
        using var root = new TestDirectory();
        var segmentDirectory = root.Path("segments");
        Directory.CreateDirectory(segmentDirectory);
        File.WriteAllBytes(Path.Combine(segmentDirectory, "0000.ts"), [1]);
        File.WriteAllBytes(Path.Combine(segmentDirectory, "0002.ts"), []);

        var exception = Assert.Throws<IOException>(() =>
            HlsSegmentMerger.EnsureSegmentsReadyForMerge(
                segmentDirectory,
                totalSegments: 3,
                failedIndices: []));

        Assert.Contains("1, 2", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IsSuccessfulFfmpegMerge_RequiresZeroExitCodeAndNonEmptyStagedOutput()
    {
        using var root = new TestDirectory();
        var muxedOutputPath = root.Path("muxed.mp4");
        File.WriteAllBytes(muxedOutputPath, [1, 2, 3]);

        Assert.False(HlsSegmentMerger.IsSuccessfulFfmpegMerge(
            new ProcessOutput("", "ffmpeg failed", 1),
            muxedOutputPath));
        Assert.True(HlsSegmentMerger.IsSuccessfulFfmpegMerge(
            new ProcessOutput("", "", 0),
            muxedOutputPath));

        File.WriteAllBytes(muxedOutputPath, []);
        Assert.False(HlsSegmentMerger.IsSuccessfulFfmpegMerge(
            new ProcessOutput("", "", 0),
            muxedOutputPath));
    }

    [Fact]
    public void IsSuccessfulFfmpegMerge_DoesNotTreatExistingFinalFileAsNewOutput()
    {
        using var root = new TestDirectory();
        var finalOutputPath = root.Path("video.mp4");
        File.WriteAllText(finalOutputPath, "existing output");
        using var workingPaths = new HlsWorkingFiles(root.DirectoryPath);

        var success = HlsSegmentMerger.IsSuccessfulFfmpegMerge(
            new ProcessOutput("", "", 0),
            workingPaths.MuxedOutputPath);

        Assert.False(success);
        Assert.Equal("existing output", File.ReadAllText(finalOutputPath));
    }

    [Fact]
    public void PromoteFfmpegOutputIfSuccessful_MoveFailureCannotReturnSuccess()
    {
        using var root = new TestDirectory();
        var muxedOutputPath = root.Path("muxed.mp4");
        var finalOutputPath = root.Path("video.mp4");
        File.WriteAllText(muxedOutputPath, "new output");
        File.WriteAllText(finalOutputPath, "existing output");

        using (new FileStream(
                   finalOutputPath,
                   FileMode.Open,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            var exception = Record.Exception(() =>
                HlsSegmentMerger.PromoteFfmpegOutputIfSuccessful(
                    new ProcessOutput("", "", 0),
                    muxedOutputPath,
                    finalOutputPath));
            Assert.True(
                exception is IOException or UnauthorizedAccessException,
                $"Unexpected exception: {exception}");
        }

        Assert.True(File.Exists(muxedOutputPath));
        Assert.Equal("existing output", File.ReadAllText(finalOutputPath));
    }

    [Fact]
    public void PromoteFfmpegOutputIfSuccessful_NeverOverwritesExistingOutput()
    {
        using var root = new TestDirectory();
        var muxedOutputPath = root.Path("muxed.mp4");
        var finalOutputPath = root.Path("video.mp4");
        File.WriteAllText(muxedOutputPath, "new output");
        File.WriteAllText(finalOutputPath, "existing output");

        Assert.Throws<IOException>(() =>
            HlsSegmentMerger.PromoteFfmpegOutputIfSuccessful(
                new ProcessOutput("", "", 0),
                muxedOutputPath,
                finalOutputPath));

        Assert.Equal("new output", File.ReadAllText(muxedOutputPath));
        Assert.Equal("existing output", File.ReadAllText(finalOutputPath));
    }

    [Fact]
    public async Task DownloadAsync_PropagatesCancellationWhileLoadingPlaylist()
    {
        using var root = new TestDirectory();
        var config = new ConfigService(root.Path("config"));
        var service = new M3u8DownloadService(config, new EnvironmentService());
        var task = new DownloadTask
        {
            Url = "https://example.test/video.m3u8",
            Title = "cancelled video",
            OutputDirectory = root.Path("output")
        };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadAsync(task, ct: cancellation.Token));

        Assert.Equal(DownloadStatus.Cancelled, task.Status);
        using var replacement = DownloadOutputPathReservation.Reserve(
            task.OutputDirectory,
            "cancelled video.mp4");
        Assert.Equal(root.Path("output", "cancelled video.mp4"), replacement.Path);
    }

    [Fact]
    public async Task DownloadAsync_ReleasesOutputPathReservationAfterRequestSetupFailure()
    {
        using var root = new TestDirectory();
        var config = new ConfigService(root.Path("config"));
        var service = new M3u8DownloadService(config, new EnvironmentService());
        var task = new DownloadTask
        {
            Url = "relative-video.m3u8",
            Title = "failed video",
            OutputDirectory = root.Path("output")
        };

        await Assert.ThrowsAsync<Exception>(() => service.DownloadAsync(task));

        Assert.Equal(DownloadStatus.Failed, task.Status);
        using var replacement = DownloadOutputPathReservation.Reserve(
            task.OutputDirectory,
            "failed video.mp4");
        Assert.Equal(root.Path("output", "failed video.mp4"), replacement.Path);
    }

    [Fact]
    public async Task PeriodicProgressReporter_StopsReportingAfterCancellationIsAwaited()
    {
        var reportCount = 0;
        var firstReport = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress<DownloadProgress>(_ =>
        {
            Interlocked.Increment(ref reportCount);
            firstReport.TrySetResult();
        });
        using var cancellation = new CancellationTokenSource();
        var reporterTask = HlsSegmentDownloader.RunPeriodicProgressReporterAsync(
            () => new DownloadProgress(),
            progress,
            TimeSpan.FromMilliseconds(10),
            cancellation.Token);

        await firstReport.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reporterTask);
        var countAfterReporterStopped = Volatile.Read(ref reportCount);

        await Task.Delay(50);

        Assert.Equal(countAfterReporterStopped, Volatile.Read(ref reportCount));
    }

    [Fact]
    public void DownloadAsync_CancelsAndAwaitsSpeedReporterBeforeLeavingSegmentPhase()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "Hls", "HlsSegmentDownloader.cs")));

        Assert.Contains("speedReportCancellation.Cancel();", source, StringComparison.Ordinal);
        Assert.Contains("await speedReportTask;", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run(async () =>", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetryFailedSegmentsAsync_UsesConfiguredParallelism()
    {
        var failedIndices = new[] { 0, 1, 2 };
        var segments = new[] { "segment-0.ts", "segment-1.ts", "segment-2.ts" };
        var releaseDownloads = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTwoStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeDownloads = 0;
        var startedDownloads = 0;
        var peakActiveDownloads = 0;

        async Task<bool> DownloadSegmentAsync(int index, string segmentUrl, CancellationToken token)
        {
            var active = Interlocked.Increment(ref activeDownloads);
            try
            {
                UpdatePeakActiveDownloads(active);

                if (Interlocked.Increment(ref startedDownloads) == 2)
                    firstTwoStarted.SetResult(true);

                await releaseDownloads.Task.WaitAsync(TimeSpan.FromSeconds(2));
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref activeDownloads);
            }
        }

        var retryTask = HlsSegmentDownloader.DownloadSegmentsWithWorkersAsync(
            segments, maxParallelSegments: 2, DownloadSegmentAsync, onSegmentCompleted: null,
            CancellationToken.None, segmentIndices: failedIndices);

        await firstTwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseDownloads.SetResult(true);
        var stillFailed = await retryTask;

        Assert.Empty(stillFailed);
        Assert.Equal(2, peakActiveDownloads);

        void UpdatePeakActiveDownloads(int active)
        {
            while (true)
            {
                var observedPeak = Volatile.Read(ref peakActiveDownloads);
                if (active <= observedPeak)
                    return;

                if (Interlocked.CompareExchange(ref peakActiveDownloads, active, observedPeak) == observedPeak)
                    return;
            }
        }
    }

    [Fact]
    public async Task DownloadSegmentsWithWorkersAsync_UsesFixedWorkersAndReturnsFailedIndicesInOrder()
    {
        var segments = Enumerable.Range(0, 20).Select(index => $"segment-{index}.ts").ToArray();
        var releaseFirstWave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFourStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeDownloads = 0;
        var startedDownloads = 0;
        var peakActiveDownloads = 0;
        var completedIndices = new List<int>();

        async Task<bool> DownloadSegmentAsync(int index, string segmentUrl, CancellationToken token)
        {
            Assert.Equal(segments[index], segmentUrl);
            var active = Interlocked.Increment(ref activeDownloads);
            try
            {
                UpdatePeakActiveDownloads(active);

                if (Interlocked.Increment(ref startedDownloads) == 4)
                    firstFourStarted.SetResult(true);

                if (Volatile.Read(ref startedDownloads) <= 4)
                    await releaseFirstWave.Task.WaitAsync(TimeSpan.FromSeconds(2));

                return index is not (3 or 11);
            }
            finally
            {
                Interlocked.Decrement(ref activeDownloads);
            }
        }

        var downloadTask = HlsSegmentDownloader.DownloadSegmentsWithWorkersAsync(
            segments,
            maxParallelSegments: 4,
            DownloadSegmentAsync,
            index =>
            {
                lock (completedIndices)
                {
                    completedIndices.Add(index);
                }
            },
            CancellationToken.None);

        await firstFourStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4, Volatile.Read(ref startedDownloads));

        releaseFirstWave.SetResult(true);
        var failedIndices = await downloadTask;

        Assert.Equal(4, peakActiveDownloads);
        Assert.Equal([3, 11], failedIndices);
        Assert.DoesNotContain(3, completedIndices);
        Assert.DoesNotContain(11, completedIndices);

        void UpdatePeakActiveDownloads(int active)
        {
            while (true)
            {
                var observedPeak = Volatile.Read(ref peakActiveDownloads);
                if (active <= observedPeak)
                    return;

                if (Interlocked.CompareExchange(ref peakActiveDownloads, active, observedPeak) == observedPeak)
                    return;
            }
        }
    }

    [Fact]
    public void MergeSegments_UsesAsyncBufferedFileStreams()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "Hls", "HlsSegmentMerger.cs")));

        Assert.Contains("SegmentIoBufferSize", source, StringComparison.Ordinal);
        Assert.Contains("FileAccess.Read, FileShare.Read, SegmentIoBufferSize, useAsync: true", source, StringComparison.Ordinal);
        Assert.Contains("CopyToAsync(outfile, SegmentIoBufferSize, ct)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadSegments_RentsAndReturnsSegmentBuffer()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "Hls", "HlsSegmentTransfer.cs")));

        Assert.Contains("HttpTransferStream.CopyAsync(", source, StringComparison.Ordinal);
        var transfer = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "Http", "HttpTransferStream.cs")));
        Assert.Contains("ArrayPool<byte>.Shared.Rent(bufferSize)", transfer, StringComparison.Ordinal);
        Assert.Contains("ArrayPool<byte>.Shared.Return(buffer)", transfer, StringComparison.Ordinal);
        Assert.DoesNotContain("new byte[bufferSize]", transfer, StringComparison.Ordinal);
        Assert.DoesNotContain("new byte[SegmentIoBufferSize]", source, StringComparison.Ordinal);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class MasterPlaylistDownloadServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _serverTask;
        private readonly object _pathsLock = new();
        private readonly List<string> _requestedPaths = [];

        public MasterPlaylistDownloadServer()
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            MasterUrl = $"http://127.0.0.1:{port}/master.m3u8";
            _serverTask = Task.Run(ServeAsync);
        }

        public string MasterUrl { get; }

        public IReadOnlyList<string> RequestedPaths
        {
            get
            {
                lock (_pathsLock)
                    return _requestedPaths.ToArray();
            }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!_cancellation.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
                    _ = ServeClientAsync(client);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var requestBuffer = new byte[2048];
                    var request = new StringBuilder();
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(requestBuffer, _cancellation.Token);
                        if (read == 0)
                            return;
                        request.Append(Encoding.ASCII.GetString(requestBuffer, 0, read));
                    }

                    var requestLine = request.ToString().Split("\r\n", 2, StringSplitOptions.None)[0];
                    var requestParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var path = requestParts.Length > 1 ? requestParts[1] : "/";
                    lock (_pathsLock)
                        _requestedPaths.Add(path);

                    var body = path switch
                    {
                        "/master.m3u8" => "#EXTM3U\n"
                            + "#EXT-X-STREAM-INF:BANDWIDTH=800000\n"
                            + "low/index.m3u8\n"
                            + "#EXT-X-STREAM-INF:BANDWIDTH=2400000\n"
                            + "high/index.m3u8\n",
                        "/low/index.m3u8" => "#EXTM3U\n#EXTINF:1,\nsegment.ts\n",
                        "/high/index.m3u8" => "#EXTM3U\n#EXTINF:1,\nsegment.ts\n",
                        "/low/segment.ts" => "low-quality",
                        "/high/segment.ts" => "high-quality",
                        _ => "not found"
                    };
                    var status = path is "/master.m3u8" or "/low/index.m3u8" or "/high/index.m3u8"
                        or "/low/segment.ts" or "/high/segment.ts"
                        ? "200 OK"
                        : "404 Not Found";
                    var bodyBytes = Encoding.UTF8.GetBytes(body);
                    var headers = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\n"
                        + "Content-Type: application/vnd.apple.mpegurl\r\n"
                        + $"Content-Length: {bodyBytes.Length}\r\n"
                        + "Connection: close\r\n\r\n");
                    await stream.WriteAsync(headers, _cancellation.Token);
                    await stream.WriteAsync(bodyBytes, _cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            _listener.Stop();
            try
            {
                _serverTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
            }
            _cancellation.Dispose();
        }
    }
}

using System.IO;
using static EasyGet.Services.HlsWorkingFiles;

namespace EasyGet.Services;

/// <summary>验证分片后依序拼接，优先用 ffmpeg 封装，失败时保留原始容器。</summary>
internal static class HlsSegmentMerger
{
    internal static async Task ConcatenateAsync(
        HlsWorkingFiles files, M3u8MediaPlaylist playlist, IReadOnlyList<int> failedIndices,
        Action<string>? logCallback, CancellationToken ct)
    {
        EnsureSegmentsReadyForMerge(files.SegmentDirectory, playlist.Segments.Count, failedIndices);
        logCallback?.Invoke("[m3u8] 分片下载完成，开始拼接...");
        await using var outfile = new FileStream(files.TransportStreamPath,
            FileMode.Create, FileAccess.Write, FileShare.None, SegmentIoBufferSize, useAsync: true);

        if (playlist.InitializationSegment is not null)
            await AppendAsync(files.InitializationPath);
        for (var index = 0; index < playlist.Segments.Count; index++)
            await AppendAsync(files.SegmentPath(index));

        async Task AppendAsync(string partPath)
        {
            await using var infile = new FileStream(partPath, FileMode.Open,
                FileAccess.Read, FileShare.Read, SegmentIoBufferSize, useAsync: true);
            await infile.CopyToAsync(outfile, SegmentIoBufferSize, ct);
        }
    }

    internal static async Task<string> SaveAsync(
        HlsWorkingFiles files, string firstSegmentUrl, string finalMp4Path, string? ffmpegPath,
        Action<string>? logCallback, CancellationToken ct)
    {
        var outputTsPath = files.TransportStreamPath;
        var muxedOutputPath = files.MuxedOutputPath;
        bool convertSuccess = false;

        if (!string.IsNullOrWhiteSpace(ffmpegPath) && File.Exists(outputTsPath))
        {
            try
            {
                // 确保输出路径目录存在
                Directory.CreateDirectory(Path.GetDirectoryName(finalMp4Path)!);

                var arguments = new[] { "-y", "-i", outputTsPath, "-c", "copy", muxedOutputPath };
                logCallback?.Invoke($"[m3u8] 运行 ffmpeg: {ffmpegPath} {string.Join(' ', arguments)}");

                var processResult = await MediaProcessRunner.RunProcessAsync(
                    ffmpegPath,
                    arguments,
                    TimeSpan.FromMinutes(10),
                    ct);
                ct.ThrowIfCancellationRequested();
                convertSuccess = PromoteFfmpegOutputIfSuccessful(
                    processResult,
                    muxedOutputPath,
                    finalMp4Path);
                if (convertSuccess)
                {
                    logCallback?.Invoke($"[m3u8] 转换成功！已生成 MP4: {finalMp4Path}");
                    File.Delete(outputTsPath);
                }
                else
                {
                    TryDeleteTemporaryFile(muxedOutputPath);
                    logCallback?.Invoke(
                        $"[m3u8] ffmpeg 封装未成功（退出码: {processResult.ExitCode}），将保留原始流。");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteTemporaryFile(muxedOutputPath);
                logCallback?.Invoke($"[m3u8] 使用 ffmpeg 封装 MP4 失败: {ex.Message}");
            }
        }

        var savedPath = finalMp4Path;
        if (!convertSuccess)
        {
            ct.ThrowIfCancellationRequested();
            // An EXT-X-MAP initialization segment may precede fragmented MP4.
            // A concatenated transport stream is not an MP4 just because the name ends in .mp4.
            var extension = GetUnmuxedExtension(outputTsPath, firstSegmentUrl);
            var fallback = Path.ChangeExtension(finalMp4Path, extension);
            using var alternate = File.Exists(fallback) || Directory.Exists(fallback)
                ? DownloadOutputPathReservation.Reserve(Path.GetDirectoryName(finalMp4Path)!, Path.GetFileName(fallback))
                : null;
            savedPath = alternate?.Path ?? fallback;
            File.Move(outputTsPath, savedPath, overwrite: false);
            logCallback?.Invoke($"[m3u8] 已保留未重新封装的原始流: {savedPath}");
        }
        return savedPath;
    }

    internal static string GetUnmuxedExtension(string path, string firstSegmentUrl)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && (header[4..].SequenceEqual("ftyp"u8) || header[4..].SequenceEqual("styp"u8)))
            return ".mp4";
        var extension = Path.GetExtension(new Uri(firstSegmentUrl).AbsolutePath).ToLowerInvariant();
        return extension is ".aac" or ".mp3" or ".ac3" ? extension : ".ts";
    }

    internal static void EnsureSegmentsReadyForMerge(
        string segmentDirectory,
        int totalSegments,
        IReadOnlyList<int> failedIndices)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSegments);
        ArgumentNullException.ThrowIfNull(failedIndices);

        var unavailableIndices = failedIndices
            .Where(index => index >= 0 && index < totalSegments)
            .ToHashSet();
        for (var index = 0; index < totalSegments; index++)
        {
            var partPath = GetSegmentPath(segmentDirectory, index);
            if (!File.Exists(partPath) || new FileInfo(partPath).Length == 0)
                unavailableIndices.Add(index);
        }

        if (unavailableIndices.Count == 0)
            return;

        var indexText = string.Join(", ", unavailableIndices.Order());
        throw new IOException(
            $"M3U8 分片下载不完整，缺失或无效的分片索引: {indexText}。已停止合并，避免生成损坏文件。");
    }

    internal static bool IsSuccessfulFfmpegMerge(
        ProcessOutput processResult,
        string muxedOutputPath)
    {
        ArgumentNullException.ThrowIfNull(processResult);
        ArgumentException.ThrowIfNullOrWhiteSpace(muxedOutputPath);

        return processResult.ExitCode == 0
               && File.Exists(muxedOutputPath)
               && new FileInfo(muxedOutputPath).Length > 0;
    }

    internal static bool PromoteFfmpegOutputIfSuccessful(
        ProcessOutput processResult,
        string muxedOutputPath,
        string finalOutputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(finalOutputPath);
        if (!IsSuccessfulFfmpegMerge(processResult, muxedOutputPath))
            return false;

        File.Move(muxedOutputPath, finalOutputPath, overwrite: false);
        return true;
    }
}

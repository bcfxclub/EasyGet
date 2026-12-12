namespace EasyGet.Services;

/// <summary>一次 HLS 下载独占的临时文件。清理范围不包含最终输出。</summary>
internal sealed class HlsWorkingFiles : IDisposable
{
    internal const int SegmentIoBufferSize = 81920;
    private readonly Action<string>? _log;

    internal HlsWorkingFiles(string outputDirectory, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        _log = log;
        SegmentDirectory = Path.Combine(outputDirectory, $"temp_segments_{OperationId}");
        TransportStreamPath = Path.Combine(outputDirectory, $"temp_output_{OperationId}.ts");
        MuxedOutputPath = Path.Combine(outputDirectory, $"temp_output_{OperationId}.mp4");
    }

    internal string OperationId { get; } = Guid.NewGuid().ToString("N");
    internal string SegmentDirectory { get; }
    internal string TransportStreamPath { get; }
    internal string MuxedOutputPath { get; }
    internal string InitializationPath => Path.Combine(SegmentDirectory, "init.segment");
    internal string SegmentPath(int index) => GetSegmentPath(SegmentDirectory, index);
    internal static string GetSegmentPath(string directory, int index) => Path.Combine(directory, $"{index:D4}.ts");

    public void Dispose()
    {
        StorageFiles.TryDeleteFile(TransportStreamPath);
        StorageFiles.TryDeleteFile(MuxedOutputPath);
        try
        {
            if (Directory.Exists(SegmentDirectory))
                Directory.Delete(SegmentDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[m3u8] 清理临时目录失败: {ex.Message}");
        }
    }
}

using EasyGet.Models;

namespace EasyGet.Services.Agent;

/// <summary>Verify the files reported by the engine, including partial results when a batch fails.</summary>
internal static class AgentOutputVerifier
{
    internal static AgentItem Verify(AgentItem item, DownloadTask task, AgentError? error, string? requestedFormat = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(task.OutputDirectory));
        var files = task.OutputFilePaths.Count > 0 ? task.OutputFilePaths : [task.OutputFilePath];
        var verified = new List<string>();
        long bytes = 0;
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var file = new FileInfo(path);
            var relative = Path.GetRelativePath(root, file.FullName);
            if (Path.IsPathRooted(relative) || relative.StartsWith(@"..\", StringComparison.Ordinal)
                || file.Extension.Equals(".part", StringComparison.OrdinalIgnoreCase)
                || !file.Exists || file.Length == 0)
                continue;
            verified.Add(file.FullName);
            bytes += file.Length;
        }
        if (error == null && (verified.Count == 0 || verified.Count != files.Count))
            error = new("invalid_output", "未找到全部完整的输出文件。", "check_files");
        if (error == null && item.Engine == "m3u8" && requestedFormat == "mp4"
            && !Path.GetExtension(verified[0]).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            error = new("format_unavailable", "未能封装为 MP4，已保留原始流。", "check_files");
        return item with { Error = error, Files = verified.ToArray(), Bytes = bytes };
    }
}

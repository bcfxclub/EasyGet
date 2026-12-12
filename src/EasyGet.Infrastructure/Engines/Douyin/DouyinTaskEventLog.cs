using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>记录任务最近的事件，并格式化直播、转写、数据库和作者摘要。</summary>
internal static class DouyinTaskEventLog
{
    private const int MaxTaskEventLogLines = 6;

    internal static void AppendTaskEvent(DownloadTask task, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var existingLines = task.DouyinTaskEventLog
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        existingLines.Add(message.Trim());
        if (existingLines.Count > MaxTaskEventLogLines)
            existingLines = existingLines[^MaxTaskEventLogLines..];

        task.DouyinTaskEventLog = string.Join(Environment.NewLine, existingLines);
    }

    internal static string FormatTerminalEvent(string statusText, string message)
    {
        var detail = message.Trim();
        return string.IsNullOrWhiteSpace(detail)
            ? statusText
            : $"{statusText}: {detail}";
    }

    internal static string FormatLiveRoomSummary(DouyinSidecarMessage message)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(message.LiveAuthorName))
            parts.Add(message.LiveAuthorName.Trim());
        if (!string.IsNullOrWhiteSpace(message.LiveRoomStatusText))
            parts.Add(message.LiveRoomStatusText.Trim());
        else if (message.LiveRoomStatus.HasValue)
            parts.Add($"状态 {message.LiveRoomStatus.Value}");
        if (!string.IsNullOrWhiteSpace(message.LiveRoomTitle))
            parts.Add(message.LiveRoomTitle.Trim());

        return parts.Count == 0 ? "" : $"直播间: {string.Join(" · ", parts)}";
    }

    internal static string FormatTranscriptSummary(DouyinSidecarMessage message)
    {
        if (message.TranscriptFileCount is not { } count || count <= 0)
            return "";

        return $"转写文件: {count} 个";
    }

    internal static string FormatDatabaseSummary(DouyinSidecarMessage message)
    {
        if (message.DatabaseEnabled is not true)
            return "";

        return message.DatabaseExists is false
            ? "数据库: 已启用（文件未生成）"
            : "数据库: 已启用";
    }

    internal static string FormatAuthorSummary(DouyinSidecarMessage message)
    {
        if (message.AuthorSummaries.Count == 0)
            return "";

        var parts = message.AuthorSummaries
            .Take(3)
            .Select(author => $"{author.AuthorName} {FormatWorkCount(author.WorkCount)}")
            .ToList();
        if (message.AuthorSummaries.Count > parts.Count)
            parts.Add($"等 {message.AuthorSummaries.Count} 位作者");

        return $"作者: {string.Join("、", parts)}";
    }

    private static string FormatWorkCount(int count)
        => count == 1 ? "1 个作品" : $"{count} 个作品";
}

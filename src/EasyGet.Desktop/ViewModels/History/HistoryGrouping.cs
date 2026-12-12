using System.IO;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>Build the folder and card lists in history order without mutating the view or its input.</summary>
internal sealed record HistoryGrouping(
    IReadOnlyList<DownloadHistoryGroup> Groups,
    IReadOnlyList<DownloadHistoryGroup> BatchFolders,
    int VisibleCount,
    DownloadHistoryGroup? SelectedBatch)
{
    internal static HistoryGrouping Build(IReadOnlyList<DownloadHistory> visibleItems, string? selectedBatchKey)
    {
        var folders = new List<DownloadHistoryGroup>();
        var groups = new List<DownloadHistoryGroup>();
        var groupsByKey = new Dictionary<string, List<DownloadHistory>>(StringComparer.Ordinal);
        var legacyGroupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();
        foreach (var item in visibleItems)
        {
            string key;
            if (item.IsBatchHistory)
            {
                key = $"batch:{item.BatchId}";
            }
            else if (BatchDownloadOrganizer.TryDescribeCollectionUrl(
                         item.Url,
                         out var legacyCollectionKey,
                         out var legacyDisplayName))
            {
                key = $"legacy:{legacyCollectionKey}";
                legacyGroupNames[key] = legacyDisplayName;
            }
            else
            {
                // 普通单条历史共用一个展示组，让 WrapPanel 能在同一行排列多张卡片。
                key = "standalone";
            }
            if (!groupsByKey.TryGetValue(key, out var groupItems))
            {
                groupItems = [];
                groupsByKey.Add(key, groupItems);
                orderedKeys.Add(key);
            }
            groupItems.Add(item);
        }

        foreach (var key in orderedKeys)
        {
            var items = groupsByKey[key];
            var first = items[0];
            var isLegacyCollection = key.StartsWith("legacy:", StringComparison.Ordinal);
            var isBatch = first.IsBatchHistory || (isLegacyCollection && items.Count > 1);
            var inferredCollectionTitle = items
                .Select(item => CollectionNamingService.TryExtractCollectionTitle(
                    item.Title,
                    out var title)
                    ? title
                    : "")
                .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
            var name = first.IsBatchHistory
                ? ResolveBatchName(first, inferredCollectionTitle)
                : inferredCollectionTitle
                    ?? legacyGroupNames.GetValueOrDefault(key, first.Title);
            var group = new DownloadHistoryGroup
            {
                Key = key,
                BatchId = first.BatchId,
                Name = name,
                Directory = first.IsBatchHistory
                    ? first.BatchDirectory
                    : ResolveCommonOutputDirectory(items),
                IsBatch = isBatch,
                Items = items,
                IsExpanded = !isBatch,
                IsSelected = string.Equals(selectedBatchKey, key, StringComparison.Ordinal)
            };

            if (isBatch)
                folders.Add(group);
            else
                groups.Add(group);
        }

        var selectedBatch = string.IsNullOrWhiteSpace(selectedBatchKey)
            ? null
            : folders.FirstOrDefault(group => group.Key == selectedBatchKey);
        if (selectedBatch is null)
            return new HistoryGrouping(groups, folders, visibleItems.Count, null);

        selectedBatch.IsExpanded = true;
        return new HistoryGrouping([selectedBatch], folders, selectedBatch.ItemCount, selectedBatch);
    }

    internal static string ResolveCommonOutputDirectory(IReadOnlyList<DownloadHistory> items)
        => BatchDownloadOrganizer.ResolveCommonOutputDirectory(
            items.Select(item => item.FilePath));

    private static string ResolveBatchName(
        DownloadHistory history,
        string? inferredCollectionTitle)
    {
        if (!string.IsNullOrWhiteSpace(history.BatchName)
            && (!history.BatchName.StartsWith("Bilibili 合集 ·", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(inferredCollectionTitle)))
        {
            return history.BatchName;
        }

        if (!string.IsNullOrWhiteSpace(inferredCollectionTitle))
            return inferredCollectionTitle;

        if (!string.IsNullOrWhiteSpace(history.BatchDirectory))
        {
            try
            {
                var directoryName = Path.GetFileName(
                    history.BatchDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(directoryName))
                    return directoryName;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return "批量下载";
    }

    internal static long SumFileSizes(IEnumerable<DownloadHistory> items)
    {
        var total = 0L;
        foreach (var item in items)
        {
            var size = Math.Max(0, item.FileSize);
            if (total > long.MaxValue - size)
                return long.MaxValue;
            total += size;
        }
        return total;
    }
}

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
        var ordered = new List<(string Key, string? LegacyName, List<DownloadHistory> Items)>();
        foreach (var item in visibleItems)
        {
            string? legacy = null;
            var key = item.IsBatchHistory ? $"batch:{item.BatchId}" : "standalone";
            if (!item.IsBatchHistory && BatchDownloadOrganizer.TryDescribeCollectionUrl(item.Url, out var id, out var name))
            {
                key = $"legacy:{id}";
                legacy = name;
            }
            if (!groupsByKey.TryGetValue(key, out var members))
            {
                groupsByKey.Add(key, members = []);
                ordered.Add((key, legacy, members));
            }
            members.Add(item);
        }

        DownloadHistoryGroup? selectedBatch = null;
        foreach (var (key, legacy, items) in ordered)
        {
            var first = items[0];
            var isBatch = first.IsBatchHistory || (legacy != null && items.Count > 1);
            string? inferredCollectionTitle = null;
            foreach (var item in items)
            {
                if (!CollectionNamingService.TryExtractCollectionTitle(item.Title, out var title))
                    continue;
                inferredCollectionTitle = title;
                break;
            }
            var name = first.IsBatchHistory
                ? ResolveBatchName(first, inferredCollectionTitle)
                : inferredCollectionTitle ?? legacy ?? first.Title;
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

            (isBatch ? folders : groups).Add(group);
            if (isBatch && group.IsSelected)
                selectedBatch = group;
        }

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

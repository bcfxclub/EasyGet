namespace EasyGet.ViewModels;

internal static class BatchSubscriptionPlan
{
    internal static IReadOnlyCollection<CollectionSubscriptionItemSnapshot> BuildBaseline(
        PlaylistInfo playlist,
        IReadOnlyCollection<ConfirmedBatchItem> confirmedItems)
    {
        var confirmedByKey = confirmedItems
            .Where(item => !string.IsNullOrWhiteSpace(item.CollectionEntryKey))
            .DistinctBy(item => item.CollectionEntryKey, StringComparer.Ordinal)
            .ToDictionary(item => item.CollectionEntryKey, StringComparer.Ordinal);

        return playlist.Entries
            .Select(entry => (entry, key: entry.StableKey))
            .Where(pair => !string.IsNullOrWhiteSpace(pair.key))
            .DistinctBy(pair => pair.key, StringComparer.Ordinal)
            .Select((pair, index) =>
            {
                var (entry, key) = pair;
                confirmedByKey.TryGetValue(key, out var confirmed);
                var resolvedTitle = confirmed?.ResolvedInfo?.Title?.Trim() ?? "";
                return new CollectionSubscriptionItemSnapshot
                {
                    EntryKey = key,
                    EntryId = entry.Id.Trim(),
                    Url = entry.Url.Trim(),
                    Title = string.IsNullOrWhiteSpace(entry.OriginalTitle)
                        ? resolvedTitle
                        : entry.OriginalTitle.Trim(),
                    Position = entry.OriginalIndex > 0 ? entry.OriginalIndex : index + 1
                };
            })
            .ToArray();
    }

    internal static string ResolveName(string? title, string outputDirectory)
    {
        if (!string.IsNullOrWhiteSpace(title))
            return title.Trim();

        var normalized = Path.TrimEndingDirectorySeparator(outputDirectory);
        var directoryName = Path.GetFileName(normalized);
        return string.IsNullOrWhiteSpace(directoryName) ? "合集下载" : directoryName;
    }

    // The current entry may already be in the queue when only an attachment failed.
    // Entries not submitted yet should remain eligible for the next collection refresh.
    internal static IReadOnlyList<CollectionSubscriptionItemStateUpdate> RecoverUnqueued(
        DownloadTask task,
        bool primaryEnqueued,
        IEnumerable<ConfirmedBatchItem> remaining,
        IReadOnlyDictionary<string, DownloadTask> trackingTasksByKey)
    {
        var updates = new List<CollectionSubscriptionItemStateUpdate>();
        if (!primaryEnqueued && !string.IsNullOrWhiteSpace(task.CollectionEntryKey))
            updates.Add(CollectionSubscriptionItemStateUpdate.Transition(
                task.CollectionEntryKey, CollectionSubscriptionItemState.Failed, task.Id));

        foreach (var item in remaining)
            if (trackingTasksByKey.TryGetValue(item.CollectionEntryKey, out var pending))
                updates.Add(CollectionSubscriptionItemStateUpdate.Transition(
                    item.CollectionEntryKey, CollectionSubscriptionItemState.New, pending.Id));

        return updates;
    }

    internal static DownloadBatchContext Context(CollectionSubscription saved, string title)
        => new(string.IsNullOrWhiteSpace(saved.BatchId)
                ? BatchDownloadOrganizer.CreateBatchId(saved.SourceUrl, saved.Title) : saved.BatchId,
            string.IsNullOrWhiteSpace(saved.BatchName) ? ResolveName(saved.Title, saved.OutputDirectory) : saved.BatchName,
            saved.OutputDirectory, title);
}

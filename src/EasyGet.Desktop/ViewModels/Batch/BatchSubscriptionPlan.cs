using System.IO;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

internal static class BatchSubscriptionPlan
{
    internal static IReadOnlyCollection<CollectionSubscriptionItemSnapshot> BuildBaseline(
        PlaylistInfo playlist,
        IReadOnlyCollection<ConfirmedBatchItem> confirmedItems)
    {
        var confirmedByKey = confirmedItems
            .Where(item => !string.IsNullOrWhiteSpace(item.CollectionEntryKey))
            .GroupBy(item => item.CollectionEntryKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        return playlist.Entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.StableKey))
            .GroupBy(entry => entry.StableKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select((entry, index) =>
            {
                confirmedByKey.TryGetValue(entry.StableKey, out var confirmed);
                var resolvedTitle = confirmed?.ResolvedInfo?.Title?.Trim() ?? "";
                return new CollectionSubscriptionItemSnapshot
                {
                    EntryKey = entry.StableKey,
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
        var recoveryUpdates = new List<CollectionSubscriptionItemStateUpdate>();
        if (!primaryEnqueued && !string.IsNullOrWhiteSpace(task.CollectionEntryKey))
        {
            recoveryUpdates.Add(new CollectionSubscriptionItemStateUpdate
            {
                EntryKey = task.CollectionEntryKey,
                State = CollectionSubscriptionItemState.Failed,
                TaskId = "",
                ExpectedTaskId = task.Id
            });
        }

        foreach (var pendingItem in remaining)
        {
            if (!trackingTasksByKey.TryGetValue(
                    pendingItem.CollectionEntryKey,
                    out var pendingTask))
            {
                continue;
            }

            recoveryUpdates.Add(new CollectionSubscriptionItemStateUpdate
            {
                EntryKey = pendingItem.CollectionEntryKey,
                State = CollectionSubscriptionItemState.New,
                TaskId = "",
                ExpectedTaskId = pendingTask.Id
            });
        }
        return recoveryUpdates;
    }
}

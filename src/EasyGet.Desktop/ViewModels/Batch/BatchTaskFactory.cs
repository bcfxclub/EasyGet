using System.IO;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

internal sealed record ConfirmedBatchItem(
    string Url,
    string Title,
    VideoInfo? ResolvedInfo,
    int CollectionItemIndex,
    int CollectionItemCount,
    string CollectionEntryKey,
    IReadOnlyList<MediaResourceInfo> Resources);

/// <summary>Projects a confirmed batch into queue tasks while retaining any reserved subscription task IDs.</summary>
internal sealed class BatchTaskFactory(
    string format,
    string quality,
    string outputDirectory,
    DownloadBatchContext? batch,
    CollectionSubscription? trackingSubscription,
    bool preserveCollectionIndexes,
    bool appendToFolder,
    int itemCount)
{
    internal (DownloadTask Task, VideoInfo Info) CreatePrimary(
        ConfirmedBatchItem item, int index, DownloadTask? preparedTask)
    {
        // History does not persist collection indexes, so manual appends stay unnumbered
        // instead of guessing a next index from the number of completed history rows.
        var collectionItemIndex = preserveCollectionIndexes
            ? item.CollectionItemIndex
            : !appendToFolder
                ? index + 1
                : 0;
        var collectionItemCount = batch is null
            ? 0
            : preserveCollectionIndexes
                ? item.CollectionItemCount
                : !appendToFolder
                    ? itemCount
                    : 0;
        var task = preparedTask ?? new DownloadTask();
        task.Url = item.Url;
        task.Title = item.Title.Trim();
        task.Format = format;
        task.Quality = quality;
        task.Subtitle = trackingSubscription?.Subtitle ?? "none";
        task.OutputDirectory = outputDirectory;
        task.BatchId = batch?.Id ?? "";
        task.BatchName = batch?.Name ?? "";
        task.BatchDirectory = batch?.Directory ?? "";
        task.CollectionTitle = batch?.CollectionTitle ?? "";
        task.CollectionItemIndex = batch is null ? 0 : collectionItemIndex;
        task.CollectionItemCount = collectionItemCount;
        task.CollectionSubscriptionId = trackingSubscription?.Id ?? 0;
        task.CollectionEntryKey = trackingSubscription is null
            ? ""
            : item.CollectionEntryKey;
        var resolvedInfo = item.ResolvedInfo ?? new VideoInfo
        {
            Url = item.Url,
            Title = item.Title.Trim()
        };
        return (task, resolvedInfo);
    }

    internal (DownloadTask Task, VideoInfo Info) CreateResource(MediaResourceInfo resource)
    {
        var resourceTitle = string.IsNullOrWhiteSpace(resource.Title)
            ? GetResourceFileName(resource.Url)
            : resource.Title.Trim();
        var resourceExtension = HttpResourceDownloadService.ResolveExtension(
            resource.Url,
            resource.Extension,
            resource.MimeType);
        var resourceTask = new DownloadTask
        {
            Url = resource.Url,
            Title = resourceTitle,
            Format = resourceExtension,
            Quality = "best",
            OutputDirectory = outputDirectory,
            BatchId = batch?.Id ?? "",
            BatchName = batch?.Name ?? "",
            BatchDirectory = batch?.Directory ?? "",
            CollectionTitle = batch?.CollectionTitle ?? "",
            ResourceExtension = resourceExtension,
            ResourceMimeType = resource.MimeType,
            IsNonVideoResource = true
        };
        return (resourceTask, new VideoInfo
        {
            Url = resource.Url,
            Title = resourceTitle,
            Platform = "HTTP资源",
            IsResource = true,
            Extension = resourceExtension,
            MimeType = resource.MimeType
        });
    }

    private static string GetResourceFileName(string url)
    {
        try
        {
            var uri = new Uri(url);
            var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            return string.IsNullOrWhiteSpace(name) ? "课程资源" : name;
        }
        catch (UriFormatException)
        {
            return "课程资源";
        }
    }
}

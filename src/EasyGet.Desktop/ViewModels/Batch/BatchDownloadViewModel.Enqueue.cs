using System.IO;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class BatchDownloadViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartBatchDownload))]
    private async Task StartBatchDownload()
    {
        if (!CanStartBatchDownload())
            return;

        var draftsAreExactCollectionImport = _draftsAreExactCollectionImport;
        var draftCollectionTitle = _draftCollectionTitle;
        var pendingCollectionInfo = _pendingCollectionInfo;
        var shouldTrackCollection = TrackCollectionUpdates
                                    && draftsAreExactCollectionImport
                                    && pendingCollectionInfo is not null
                                    && !string.IsNullOrWhiteSpace(pendingCollectionInfo.SourceUrl)
                                    && !string.IsNullOrWhiteSpace(pendingCollectionInfo.CanonicalKey)
                                    && _historyService is not null;
        var allConfirmedItems = PendingItems
            .Where(item => !string.IsNullOrWhiteSpace(item.Title))
            .Select(item => new ConfirmedBatchItem(
                item.Url,
                item.Title.Trim(),
                item.ResolvedInfo,
                item.CollectionItemIndex,
                item.CollectionItemCount,
                item.CollectionEntryKey,
                item.Resources))
            .ToList();
        var knownUrls = new HashSet<string>(
            _downloadManager.Tasks.Select(task => task.Url),
            StringComparer.Ordinal);
        var confirmedItems = allConfirmedItems
            .Where(item => knownUrls.Add(item.Url))
            .ToList();
        var urls = confirmedItems.Select(item => item.Url).ToList();
        var skippedHistoryDuplicateUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (urls.Count == 0 && !shouldTrackCollection)
        {
            RequestShowNotification?.Invoke("没有新增任务：这些链接已经在下载队列中", false);
            return;
        }

        IsDownloading = true;
        var enqueuedCount = 0;
        var existingCollection = SelectedCollectionFolder;
        var requestedDownloadDirectory = DownloadDirectory;
        try
        {
            var existingTrackingSubscription = shouldTrackCollection
                ? await _historyService!.GetCollectionSubscriptionByCanonicalKeyAsync(
                    pendingCollectionInfo!.CanonicalKey)
                : null;

            if (_loadDownloadHistoryAsync is not null && _duplicateDetector is not null)
            {
                var history = await _loadDownloadHistoryAsync();
                var duplicateUrls = DownloadDuplicateDetector.FindHistoryDuplicateUrls(urls, history);
                if (duplicateUrls.Count > 0
                    && ConfirmFunc?.Invoke(
                        $"发现 {duplicateUrls.Count} 个链接已在历史或本地文件中。\n是否仍然全部重新下载？选择“否”将跳过重复项。",
                        "批量重复下载确认") != true)
                {
                    skippedHistoryDuplicateUrls.UnionWith(duplicateUrls);
                    confirmedItems = confirmedItems.Where(x => !duplicateUrls.Contains(x.Url)).ToList();
                    urls = confirmedItems.Select(x => x.Url).ToList();
                    if (urls.Count == 0 && !shouldTrackCollection)
                    {
                        RequestShowNotification?.Invoke("已跳过全部重复链接，没有新增任务。", true);
                        return;
                    }
                }
            }

            if (existingTrackingSubscription is not null
                && (string.IsNullOrWhiteSpace(existingTrackingSubscription.OutputDirectory)
                    || !Path.IsPathFullyQualified(existingTrackingSubscription.OutputDirectory)
                    || !Directory.Exists(existingTrackingSubscription.OutputDirectory)))
            {
                RequestShowNotification?.Invoke(
                    "该合集保存的下载文件夹已不存在，请前往“合集更新”重新选择下载路径。",
                    false);
                return;
            }

            if (existingTrackingSubscription is null
                && existingCollection is not null
                && !Directory.Exists(existingCollection.Directory))
            {
                RequestShowNotification?.Invoke("所选合集文件夹已不存在，请刷新列表或重新选择。", false);
                await RefreshExistingCollectionFolders();
                return;
            }

            var isReusingExistingCollection = existingTrackingSubscription is not null
                                               || existingCollection is not null;
            var collectionTitle = draftsAreExactCollectionImport
                && !string.IsNullOrWhiteSpace(draftCollectionTitle)
                    ? draftCollectionTitle
                    : existingTrackingSubscription?.Title
                      ?? existingCollection?.Name
                      ?? "";
            DownloadBatchContext? batch;
            if (existingTrackingSubscription is not null)
            {
                var trackedDirectory = existingTrackingSubscription.OutputDirectory;
                var trackedBatchId = string.IsNullOrWhiteSpace(existingTrackingSubscription.BatchId)
                    ? BatchDownloadOrganizer.CreateBatchId(
                        existingTrackingSubscription.SourceUrl,
                        existingTrackingSubscription.Title)
                    : existingTrackingSubscription.BatchId;
                var trackedBatchName = string.IsNullOrWhiteSpace(existingTrackingSubscription.BatchName)
                    ? BatchSubscriptionPlan.ResolveName(
                        existingTrackingSubscription.Title,
                        trackedDirectory)
                    : existingTrackingSubscription.BatchName;
                batch = new DownloadBatchContext(
                    trackedBatchId,
                    trackedBatchName,
                    trackedDirectory,
                    collectionTitle);
            }
            else
            {
                batch = existingCollection is null
                    ? null
                    : BatchDownloadOrganizer.ReuseExisting(
                        existingCollection.Directory,
                        existingCollection.BatchId,
                        existingCollection.Name,
                        collectionTitle);
            }
            var outputDirectory = batch?.Directory ?? requestedDownloadDirectory;

            var preflight = _preflightService.Check(outputDirectory);
            if (!preflight.CanProceed)
            {
                RequestShowNotification?.Invoke(preflight.BlockingMessage, false);
                return;
            }
            outputDirectory = preflight.OutputDirectory;
            foreach (var warning in preflight.Issues.Where(issue =>
                         issue.Severity == DownloadPreflightSeverity.Warning))
            {
                RequestShowNotification?.Invoke(warning.Message, false);
            }

            var format = DownloadOptionValues.ParseFormat(SelectedFormat);
            var quality = DownloadOptionValues.ParseQuality(SelectedQuality);

            var trackingTasksByKey = new Dictionary<string, DownloadTask>(StringComparer.Ordinal);
            if (shouldTrackCollection)
            {
                foreach (var item in confirmedItems.Where(item =>
                             !string.IsNullOrWhiteSpace(item.CollectionEntryKey)))
                {
                    trackingTasksByKey.TryAdd(item.CollectionEntryKey, new DownloadTask());
                }
            }

            CollectionSubscription? trackingSubscription = null;
            if (shouldTrackCollection)
            {
                var collectionInfo = pendingCollectionInfo!;
                var batchId = batch?.Id
                              ?? BatchDownloadOrganizer.CreateBatchId(
                                  collectionInfo.SourceUrl,
                                  collectionInfo.Title);
                var batchName = batch?.Name
                                ?? BatchSubscriptionPlan.ResolveName(
                                    collectionInfo.Title,
                                    outputDirectory);
                trackingSubscription = await _historyService!.UpsertCollectionSubscriptionAsync(
                    new CollectionSubscription
                    {
                        CanonicalKey = collectionInfo.CanonicalKey,
                        SourceUrl = collectionInfo.SourceUrl,
                        Platform = collectionInfo.ExtractorKey,
                        Title = collectionInfo.Title,
                        OutputDirectory = outputDirectory,
                        Format = format,
                        Quality = quality,
                        Subtitle = "none",
                        BatchId = batchId,
                        BatchName = batchName,
                        AutoCheckEnabled = true,
                        CheckInterval = TimeSpan.FromHours(
                            _configService.Config.CollectionRefreshIntervalHours)
                    },
                    BatchSubscriptionPlan.BuildBaseline(collectionInfo, allConfirmedItems),
                    trackingTasksByKey.Select(pair => new CollectionSubscriptionItemStateUpdate
                    {
                        EntryKey = pair.Key,
                        State = CollectionSubscriptionItemState.Queued,
                        TaskId = pair.Value.Id,
                        ExpectedTaskId = ""
                    }).Concat(allConfirmedItems
                        .Where(item => skippedHistoryDuplicateUrls.Contains(item.Url)
                                       && !string.IsNullOrWhiteSpace(item.CollectionEntryKey))
                        .Select(item => new CollectionSubscriptionItemStateUpdate
                        {
                            EntryKey = item.CollectionEntryKey,
                            State = CollectionSubscriptionItemState.Downloaded,
                            TaskId = "",
                            ExpectedTaskId = ""
                        }))
                    .ToArray());
                outputDirectory = trackingSubscription.OutputDirectory;
                format = trackingSubscription.Format;
                quality = trackingSubscription.Quality;
                batch = new DownloadBatchContext(
                    trackingSubscription.BatchId,
                    trackingSubscription.BatchName,
                    outputDirectory,
                    trackingSubscription.Title);
            }

            var factory = new BatchTaskFactory(format, quality, outputDirectory, batch,
                trackingSubscription, draftsAreExactCollectionImport, existingCollection is not null, urls.Count);
            for (var index = 0; index < confirmedItems.Count; index++)
            {
                var item = confirmedItems[index];
                trackingTasksByKey.TryGetValue(item.CollectionEntryKey, out var prepared);
                var (task, resolvedInfo) = factory.CreatePrimary(item, index, prepared);

                var primaryEnqueued = false;
                try
                {
                    await _downloadManager.EnqueueAsync(task, resolvedInfo);
                    primaryEnqueued = true;
                    enqueuedCount++;

                    foreach (var resource in item.Resources.Where(resource => resource.IsSelected))
                    {
                        if (string.IsNullOrWhiteSpace(resource.Url))
                            continue;

                        var (resourceTask, resourceInfo) = factory.CreateResource(resource);
                        await _downloadManager.EnqueueAsync(resourceTask, resourceInfo);
                        enqueuedCount++;
                    }
                }
                catch
                {
                    if (trackingSubscription is not null)
                    {
                        var recoveryUpdates = BatchSubscriptionPlan.RecoverUnqueued(
                            task, primaryEnqueued, confirmedItems.Skip(index + 1), trackingTasksByKey);

                        if (recoveryUpdates.Count > 0)
                        {
                            await _historyService!.UpdateCollectionSubscriptionItemStatesAsync(
                                trackingSubscription.Id,
                                recoveryUpdates);
                        }
                    }

                    throw;
                }
            }

            if (urls.Count == 0)
            {
                RequestShowNotification?.Invoke("合集订阅已保存，没有新增下载任务。", true);
            }
            else if (isReusingExistingCollection)
            {
                RequestShowNotification?.Invoke(
                    $"已将 {urls.Count} 个任务加入合集：{batch!.Name}",
                    true);
            }
            else
            {
                RequestShowNotification?.Invoke($"已加入 {urls.Count} 个下载任务", true);
            }

            _suppressDraftInvalidation = true;
            try
            {
                UrlsText = "";
            }
            finally
            {
                _suppressDraftInvalidation = false;
            }
            ResetNameConfirmation();
            ClearPendingCollectionImport();
            ClearPlaylistPreview();
            SelectedQueueFilter = "进行中";
        }
        catch (Exception ex)
        {
            var prefix = enqueuedCount > 0
                ? $"已加入 {enqueuedCount} 个任务，但后续任务创建失败"
                : "批量任务创建失败";
            RequestShowNotification?.Invoke($"{prefix}：{ex.Message}", false);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private bool CanStartBatchDownload()
        => IsNameConfirmationStep
           && !IsResolvingNames
           && !IsDownloading
           && !IsImportingPlaylist
           && PendingItems.Count > 0
           && PendingItems.All(item => !string.IsNullOrWhiteSpace(item.Title));
}

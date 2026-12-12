using System.Diagnostics;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>The collection title is captured once so changing the active draft cannot rename prior work.</summary>
internal sealed class BatchNameResolver(IVideoInfoProvider videoInfoProvider, string? collectionTitle)
{
    private const int MetadataResolutionConcurrency = 4;
    private const int MetadataRetryConcurrency = 1;
    private static readonly TimeSpan MetadataRetryDelay = TimeSpan.FromMilliseconds(500);

    internal async Task ResolveAsync(
        IReadOnlyCollection<BatchDownloadDraft> drafts,
        CancellationToken cancellationToken)
    {
        await ResolvePendingNamesAttemptAsync(
            drafts,
            MetadataResolutionConcurrency,
            reportFailures: false,
            cancellationToken);

        var retryDrafts = drafts
            .Where(draft => !draft.HasProvidedTitle && string.IsNullOrWhiteSpace(draft.Title))
            .ToArray();
        if (retryDrafts.Length == 0)
            return;

        await Task.Delay(MetadataRetryDelay, cancellationToken);
        await ResolvePendingNamesAttemptAsync(
            retryDrafts,
            MetadataRetryConcurrency,
            reportFailures: true,
            cancellationToken);
    }

    private async Task ResolvePendingNamesAttemptAsync(
        IReadOnlyCollection<BatchDownloadDraft> drafts,
        int maxConcurrency,
        bool reportFailures,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var resolutions = drafts.Select(async draft =>
        {
            if (draft.HasProvidedTitle)
            {
                if (!string.IsNullOrWhiteSpace(collectionTitle))
                {
                    draft.Title = CollectionNamingService.BuildItemTitle(
                        draft.Title,
                        collectionTitle,
                        draft.CollectionItemIndex,
                        draft.CollectionItemCount);
                }

                draft.ResolvedInfo = DownloadRouteResolver.TryCreateLocalVideoInfo(
                    draft.Url,
                    out var localInfo)
                        ? localInfo
                        : new VideoInfo { Url = draft.Url, Title = draft.Title.Trim() };
                return;
            }

            await gate.WaitAsync(cancellationToken);
            draft.IsResolving = true;
            try
            {
                var info = await videoInfoProvider.GetVideoInfoAsync(draft.Url, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                draft.ResolvedInfo = info;
                if (info is null)
                {
                    if (reportFailures)
                        draft.ResolutionMessage = "自动重试后仍未解析名称，请手动输入后继续";
                    return;
                }

                if (!draft.HasProvidedTitle)
                {
                    var resolvedTitle = info.Title?.Trim() ?? "";
                    draft.Title = !string.IsNullOrWhiteSpace(collectionTitle)
                            ? CollectionNamingService.BuildItemTitle(
                                resolvedTitle,
                                collectionTitle,
                                draft.CollectionItemIndex,
                                draft.CollectionItemCount)
                            : resolvedTitle;
                }

                if (string.IsNullOrWhiteSpace(draft.Title))
                {
                    if (reportFailures)
                        draft.ResolutionMessage = "自动重试后仍未解析名称，请手动输入后继续";
                }
                else
                {
                    draft.ResolutionMessage = "";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BatchNameResolver] Name resolution failed ({ex.GetType().Name})");
                if (reportFailures)
                    draft.ResolutionMessage = ex is VideoInfoFetchException
                        ? $"解析失败: {ex.Message}"
                        : "自动重试后仍未解析名称，请手动输入后继续";
            }
            finally
            {
                draft.IsResolving = false;
                gate.Release();
            }
        });

        await Task.WhenAll(resolutions);
    }
}

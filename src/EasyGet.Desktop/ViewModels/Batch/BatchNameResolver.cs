using System.Diagnostics;

namespace EasyGet.ViewModels;

/// <summary>The collection title is captured once so changing the active draft cannot rename prior work.</summary>
internal sealed class BatchNameResolver(IVideoInfoProvider videoInfoProvider, string? collectionTitle)
{
    private const string MissingTitle = "自动重试后仍未解析名称，请手动输入后继续";

    internal async Task ResolveAsync(IReadOnlyList<BatchDownloadDraft> drafts, CancellationToken token)
    {
        // Use a fixed number of workers instead of allocating a waiting task for every link.
        var index = -1;
        await Task.WhenAll(Enumerable.Range(0, Math.Min(4, drafts.Count)).Select(_ => WorkerAsync()));
        var retry = drafts.Where(d => !d.HasProvidedTitle && string.IsNullOrWhiteSpace(d.Title)).ToArray();
        if (retry.Length == 0)
            return;
        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
        foreach (var draft in retry)
            await ResolveOneAsync(draft, true, token);

        async Task WorkerAsync()
        {
            int next;
            while ((next = Interlocked.Increment(ref index)) < drafts.Count)
            {
                token.ThrowIfCancellationRequested();
                var draft = drafts[next];
                if (!draft.HasProvidedTitle)
                {
                    await ResolveOneAsync(draft, false, token);
                    continue;
                }
                draft.Title = FormatTitle(draft, draft.Title);
                draft.ResolvedInfo = DownloadRouteResolver.TryCreateLocalVideoInfo(draft.Url, out var info)
                    ? info : new VideoInfo { Url = draft.Url, Title = draft.Title.Trim() };
            }
        }
    }

    private string FormatTitle(BatchDownloadDraft draft, string title)
        => string.IsNullOrWhiteSpace(collectionTitle) || string.IsNullOrWhiteSpace(title)
            ? title : CollectionNamingService.BuildItemTitle(title, collectionTitle,
                draft.CollectionItemIndex, draft.CollectionItemCount);

    private async Task ResolveOneAsync(BatchDownloadDraft draft, bool retry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        draft.IsResolving = true;
        try
        {
            var info = await videoInfoProvider.GetVideoInfoAsync(draft.Url, token);
            token.ThrowIfCancellationRequested();
            draft.ResolvedInfo = info;
            if (info != null)
                draft.Title = FormatTitle(draft, info.Title?.Trim() ?? "");
            if (retry && string.IsNullOrWhiteSpace(draft.Title))
                draft.ResolutionMessage = MissingTitle;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Debug.WriteLine($"[BatchNameResolver] Name resolution failed ({ex.GetType().Name})");
            if (retry)
                draft.ResolutionMessage = ex is MediaMetadataException ? $"解析失败: {ex.Message}" : MissingTitle;
        }
        finally { draft.IsResolving = false; }
    }
}

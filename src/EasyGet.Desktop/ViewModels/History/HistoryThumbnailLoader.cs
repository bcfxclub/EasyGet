using System.Diagnostics;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>Owns a cancellable thumbnail pass and any incremental work added to it.</summary>
internal sealed class HistoryThumbnailLoader(HistoryThumbnailService thumbnailService) : IDisposable
{
    private readonly object _gate = new();
    private ThumbnailHydrationSession? _session;
    private bool _isDisposed;

    internal void Restart(IEnumerable<DownloadHistory> items)
    {
        var snapshot = items.ToList();
        if (snapshot.Count == 0)
        {
            Cancel();
            return;
        }

        ThumbnailHydrationSession? previousSession;
        lock (_gate)
        {
            if (_isDisposed)
                return;

            previousSession = _session;
            var nextSession = new ThumbnailHydrationSession();
            _session = nextSession;
            nextSession.Track(HydrateThumbnailsSafelyAsync(snapshot, nextSession.Token));
        }

        previousSession?.Retire();
    }

    internal void Append(IEnumerable<DownloadHistory> items)
    {
        var snapshot = items.ToList();
        if (snapshot.Count == 0)
            return;

        lock (_gate)
        {
            if (_isDisposed)
                return;

            var session = _session ??= new ThumbnailHydrationSession();
            session.Track(HydrateThumbnailsSafelyAsync(
                snapshot,
                session.Token));
        }
    }

    private async Task HydrateThumbnailsSafelyAsync(
        IReadOnlyCollection<DownloadHistory> items,
        CancellationToken cancellationToken)
    {
        try
        {
            var orderedItems = items
                .Select(item => (
                    Item: item,
                    Paths: LocalHistoryFiles.Enumerate(item).ToArray()))
                .Where(candidate => candidate.Paths.Length > 0)
                .OrderBy(candidate => string.IsNullOrWhiteSpace(candidate.Item.ThumbnailUrl) ? 0 : 1)
                .ToList();
            await Parallel.ForEachAsync(
                orderedItems,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = cancellationToken
                },
                async (candidate, ct) =>
                {
                    var localThumbnail = await thumbnailService.ResolveLocalThumbnailAsync(
                        candidate.Paths,
                        ct);
                    if (string.IsNullOrWhiteSpace(localThumbnail))
                        return;

                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher is null || dispatcher.CheckAccess())
                    {
                        candidate.Item.ThumbnailUrl = localThumbnail;
                    }
                    else
                    {
                        await dispatcher.InvokeAsync(
                            () => candidate.Item.ThumbnailUrl = localThumbnail,
                            System.Windows.Threading.DispatcherPriority.Background,
                            ct);
                    }
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer history query or application shutdown retired this hydration pass.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HistoryThumbnailLoader] Thumbnail hydration failed: {ex.Message}");
        }
    }

    internal void Cancel()
    {
        ThumbnailHydrationSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
        }

        session?.Retire();
    }

    public void Dispose()
    {
        lock (_gate)
            _isDisposed = true;
        Cancel();
    }

    private sealed class ThumbnailHydrationSession
    {
        private readonly CancellationTokenSource _source = new();
        private Task _completion = Task.CompletedTask;

        public CancellationToken Token => _source.Token;

        public void Track(Task task)
            => _completion = _completion.IsCompletedSuccessfully
                ? task
                : Task.WhenAll(_completion, task);

        public void Retire()
        {
            _source.Cancel();
            _ = DisposeWhenCompleteAsync();
        }

        private async Task DisposeWhenCompleteAsync()
        {
            try
            {
                await _completion;
            }
            catch
            {
                // Cancellation and extraction errors are already handled by the hydration task.
            }
            finally
            {
                _source.Dispose();
            }
        }
    }
}

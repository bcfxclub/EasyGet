using System.Windows.Threading;

namespace EasyGet.Services;

/// <summary>Composes the desktop queue with configured download engines and the owning dispatcher.</summary>
public class DownloadManager : DownloadQueue
{
    public DownloadManager(
        IMediaDownloadProvider ytDlpService,
        HistoryService historyService,
        ConfigService configService,
        M3u8DownloadService? m3u8DownloadService = null,
        TelegramDownloadService? telegramDownloadService = null,
        TaskQueuePersistenceService? taskQueuePersistence = null,
        HttpResourceDownloadService? resourceDownloadService = null)
        : this(ytDlpService, historyService, configService, m3u8DownloadService,
            telegramDownloadService, taskQueuePersistence, resourceDownloadService,
            System.Windows.Application.Current?.Dispatcher)
    {
    }

    internal DownloadManager(
        IMediaDownloadProvider ytDlpService,
        HistoryService historyService,
        ConfigService configService,
        M3u8DownloadService? m3u8DownloadService,
        TelegramDownloadService? telegramDownloadService,
        TaskQueuePersistenceService? taskQueuePersistence,
        HttpResourceDownloadService? resourceDownloadService,
        Dispatcher? uiDispatcher)
        : base(
            DownloadPipelineFactory.Create(ytDlpService, configService, m3u8DownloadService,
                telegramDownloadService, resourceDownloadService),
            historyService,
            configService.Config.MaxConcurrentDownloads,
            () => configService.Config.DefaultDownloadPath,
            taskQueuePersistence,
            uiDispatcher is null ? null : new WpfQueueDispatcher(uiDispatcher))
    {
    }
}

internal sealed class WpfQueueDispatcher(Dispatcher dispatcher) : IQueueDispatcher
{
    public bool Invoke(Func<bool> update)
    {
        if (dispatcher.CheckAccess())
            return update();
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return false;

        return dispatcher.Invoke(update);
    }

    public Task InvokeAsync(Func<Task> start)
    {
        if (dispatcher.CheckAccess())
            return start();
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return Task.CompletedTask;

        return dispatcher.InvokeAsync(start).Task.Unwrap();
    }

    public void Post(Action action)
    {
        // Always enqueue so bursts of state changes share one snapshot on the owner thread.
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;
        try
        {
            _ = dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The owning dispatcher shut down before the save could be posted.
        }
    }
}

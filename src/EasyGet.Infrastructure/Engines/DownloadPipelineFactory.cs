namespace EasyGet.Services;

/// <summary>Wires native transports into the shared routing and fallback policy.</summary>
internal static class DownloadPipelineFactory
{
    internal static IDownloadExecution Create(
        IMediaDownloadProvider provider,
        ConfigService config,
        M3u8DownloadService? hls = null,
        TelegramDownloadService? telegram = null,
        HttpResourceDownloadService? resource = null)
    {
        hls ??= new M3u8DownloadService(config, new EnvironmentService(config));
        telegram ??= new TelegramDownloadService(config);
        resource ??= new HttpResourceDownloadService(config);
        return new DownloadExecutionService(provider, hls.DownloadAsync, telegram.DownloadAsync,
            resource.DownloadAsync, (directory, fileName) =>
                DownloadOutputPathReservation.Reserve(directory, fileName, ytDlpTemplate: true));
    }
}

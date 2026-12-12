namespace EasyGet.ViewModels;

public interface IVideoInfoProvider
{
    Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken);
}

public sealed class YtDlpVideoInfoProvider(YtDlpService ytDlpService) : IVideoInfoProvider
{
    private readonly YtDlpService _ytDlpService = ytDlpService;

    public Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken)
        => _ytDlpService.GetVideoInfoAsync(url, cancellationToken);
}

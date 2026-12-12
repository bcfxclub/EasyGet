namespace EasyGet.Services;

public interface IEnvironmentProbe
{
    Task<EnvironmentStatus> CheckEnvironmentAsync();
}

public class EnvironmentStatus
{
    public bool HasBeenChecked { get; set; }
    public string YtDlpError { get; set; } = "";
    public string FfmpegError { get; set; } = "";
    public bool YtDlpFound { get; set; }
    public string YtDlpVersion { get; set; } = "";
    public string YtDlpPath { get; set; } = "";

    public bool FfmpegFound { get; set; }
    public string FfmpegVersion { get; set; } = "";
    public string FfmpegPath { get; set; } = "";

    public bool IsReady => YtDlpFound && FfmpegFound;

    public IReadOnlyList<string> GetMissingToolNames()
    {
        var missing = new List<string>();
        if (!YtDlpFound)
            missing.Add("yt-dlp");
        if (!FfmpegFound)
            missing.Add("ffmpeg");
        return missing;
    }

}

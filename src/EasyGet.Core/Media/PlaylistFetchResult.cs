namespace EasyGet.Services;

public sealed class PlaylistFetchResult
{
    private PlaylistFetchResult(
        bool isSuccess,
        PlaylistInfo info,
        string errorMessage,
        int? exitCode)
    {
        IsSuccess = isSuccess;
        Info = info ?? throw new ArgumentNullException(nameof(info));
        ErrorMessage = errorMessage;
        ExitCode = exitCode;
    }

    public bool IsSuccess { get; }

    /// <summary>
    /// 始终非 null。失败时可能包含进程退出前成功解析出的部分元数据，调用方不得将其应用为新快照。
    /// </summary>
    public PlaylistInfo Info { get; }

    public string ErrorMessage { get; }

    public int? ExitCode { get; }

    internal static PlaylistFetchResult Success(PlaylistInfo info, int exitCode = 0)
        => new(true, info, "", exitCode);

    internal static PlaylistFetchResult Failure(
        PlaylistInfo info,
        string errorMessage,
        int? exitCode = null)
        => new(false, info, errorMessage, exitCode);
}

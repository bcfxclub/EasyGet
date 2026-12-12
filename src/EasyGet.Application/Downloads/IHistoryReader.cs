namespace EasyGet.Services;

public interface IHistoryReader
{
    Task<List<DownloadHistory>> GetAllAsync(string? searchKeyword = null);
}

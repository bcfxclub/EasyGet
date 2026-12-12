using EasyGet.Models;

namespace EasyGet.Services;

public interface IAppSettings
{
    AppConfig Config { get; }
    string ConfigDirectory { get; }
    Task<bool> SaveAsync(CancellationToken cancellationToken = default);
}

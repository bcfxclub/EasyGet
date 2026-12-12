using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyGet.Services.Cookies;

public enum CookieSourceKind
{
    Anonymous,
    LegacyScoped,
    Browser,
    ManagedSession
}

public sealed record CookieHealthRecord(
    string PlatformId,
    CookieSourceKind Source,
    string SourceId,
    DateTime? LastSuccessUtc,
    DateTime? LastFailureUtc,
    int ConsecutiveFailures,
    CookieFailureCategory LastFailureCategory);

public interface ICookieHealthStore
{
    IReadOnlyList<CookieHealthRecord> Snapshot();

    Task RecordSuccessAsync(
        string platformId,
        CookieSourceKind source,
        BrowserProfile? profile,
        CancellationToken cancellationToken);

    Task RecordFailureAsync(
        string platformId,
        CookieSourceKind source,
        BrowserProfile? profile,
        CookieFailureCategory category,
        CancellationToken cancellationToken);

    Task ClearPlatformAsync(
        string platformId,
        CancellationToken cancellationToken);
}

public sealed class CookieHealthStore : ICookieHealthStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _filePath;
    private CookieHealthRecord[] _records;
    internal bool SessionOnly { get; init; }

    public CookieHealthStore(string applicationDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDataRoot);
        _filePath = Path.Combine(applicationDataRoot, "cookie-health.json");
        _records = LoadRecords(_filePath);
    }

    public IReadOnlyList<CookieHealthRecord> Snapshot()
        => Volatile.Read(ref _records).ToArray();

    public Task RecordSuccessAsync(string platformId, CookieSourceKind source,
        BrowserProfile? profile, CancellationToken cancellationToken)
        => RecordAsync(platformId, source, profile, null, cancellationToken);

    public Task RecordFailureAsync(string platformId, CookieSourceKind source,
        BrowserProfile? profile, CookieFailureCategory category, CancellationToken cancellationToken)
        => RecordAsync(platformId, source, profile, category, cancellationToken);

    private Task RecordAsync(string platformId, CookieSourceKind source, BrowserProfile? profile,
        CookieFailureCategory? failure, CancellationToken token)
    {
        var id = GetSourceId(source, profile);
        return UpdateAsync(platformId, current =>
        {
            var index = Array.FindIndex(current, r => r.PlatformId == platformId && r.Source == source && r.SourceId == id);
            var previous = index >= 0 ? current[index] : null;
            var next = new CookieHealthRecord[current.Length + (index < 0 ? 1 : 0)];
            current.CopyTo(next, 0);
            var now = DateTime.UtcNow;
            var failures = Math.Clamp(previous?.ConsecutiveFailures ?? 0, 0, int.MaxValue - 1);
            next[index < 0 ? current.Length : index] = failure is { } category
                ? new(platformId, source, id, previous?.LastSuccessUtc, now, failures + 1, category)
                : new(platformId, source, id, now, previous?.LastFailureUtc, 0, CookieFailureCategory.None);
            return next;
        }, token);
    }

    public Task ClearPlatformAsync(string platformId, CancellationToken cancellationToken)
        => UpdateAsync(platformId, rows => [.. rows.Where(r => r.PlatformId != platformId)], cancellationToken);

    private async Task UpdateAsync(string platformId, Func<CookieHealthRecord[], CookieHealthRecord[]> update,
        CancellationToken token)
    {
        CookieStorageKey.ValidatePlatformId(platformId);
        await _gate.WaitAsync(token);
        try
        {
            var next = update(_records);
            if (!SessionOnly)
                await PersistAsync(next, token);
            Volatile.Write(ref _records, next);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task PersistAsync(IReadOnlyList<CookieHealthRecord> records, CancellationToken token)
        => StorageFiles.SaveAsync(_filePath,
            (stream, ct) => JsonSerializer.SerializeAsync(stream, records, JsonOptions, ct), token);

    private static CookieHealthRecord[] LoadRecords(string filePath)
    {
        if (!File.Exists(filePath))
            return [];

        try
        {
            return JsonSerializer.Deserialize<CookieHealthRecord[]>(
                       File.ReadAllText(filePath),
                       JsonOptions)
                   ?? [];
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or JsonException)
        {
            return [];
        }
    }

    private static string GetSourceId(CookieSourceKind source, BrowserProfile? profile)
        => source == CookieSourceKind.Browser
            ? profile?.StableId
              ?? throw new ArgumentNullException(nameof(profile), "Browser health requires a profile.")
            : source.ToString();
}

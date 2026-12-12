using EasyGet.Services;

namespace EasyGet.Services.Cookies;

public interface IManagedLoginSessionService
{
    Task<IReadOnlyList<BrowserCookie>> GetCookiesAsync(
        MediaPlatformDefinition platform,
        CancellationToken cancellationToken);

    Task ClearAsync(string platformId, CancellationToken cancellationToken);
}

public sealed class EmptyManagedLoginSessionService : IManagedLoginSessionService
{
    public Task<IReadOnlyList<BrowserCookie>> GetCookiesAsync(
        MediaPlatformDefinition platform,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<BrowserCookie>>([]);
    }

    public Task ClearAsync(string platformId, CancellationToken cancellationToken)
    {
        CookieStorageKey.ValidatePlatformId(platformId);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

public sealed record CookieAttempt(
    CookieSourceKind Source,
    MediaPlatformDefinition Platform,
    BrowserProfile? BrowserProfile = null);

public sealed class CookieArgumentLease : IAsyncDisposable
{
    private readonly IAsyncDisposable? _ownedLease;

    private CookieArgumentLease(
        IReadOnlyList<string> arguments,
        IAsyncDisposable? ownedLease)
    {
        Arguments = arguments;
        _ownedLease = ownedLease;
    }

    public static CookieArgumentLease Empty { get; } = new([], null);

    public IReadOnlyList<string> Arguments { get; }

    public static CookieArgumentLease Browser(string profileArgument)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileArgument);
        return new(["--cookies-from-browser", profileArgument], null);
    }

    public static CookieArgumentLease File(CookieFileLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return new(lease.Arguments, lease);
    }

    public ValueTask DisposeAsync()
        => _ownedLease?.DisposeAsync() ?? ValueTask.CompletedTask;
}

public sealed class CookieAcquisitionCoordinator
{
    private readonly ConfigService _config;
    private readonly PlatformCookieVault _vault;
    private readonly IBrowserProfileDiscoveryService _profiles;
    private readonly IBrowserCookieLoginDetector _browserLoginDetector;
    private readonly ICookieHealthStore _health;
    private readonly IManagedLoginSessionService _managedLogin;
    private readonly string _temporaryDirectory;
    // An unattended caller may narrow the desktop policy, including after URL resolution.
    internal Func<string, bool>? AllowCredentials { get; init; }
    private readonly SharedRequests<IReadOnlyList<BrowserCookie>> _managedRequests = new(
        StringComparer.Ordinal, cookies => cookies.Count > 0);
    private readonly SharedRequests<BrowserEvidence> _detections = new(StringComparer.Ordinal);

    public CookieAcquisitionCoordinator(
        ConfigService config,
        PlatformCookieVault vault,
        IBrowserProfileDiscoveryService profiles,
        ICookieHealthStore health,
        IManagedLoginSessionService managedLogin,
        string temporaryDirectory,
        IBrowserCookieLoginDetector? browserLoginDetector = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(managedLogin);
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryDirectory);

        _config = config;
        _vault = vault;
        _profiles = profiles;
        _browserLoginDetector = browserLoginDetector ?? new BrowserCookieLoginDetector();
        _health = health;
        _managedLogin = managedLogin;
        _temporaryDirectory = temporaryDirectory;
    }

    public async Task<IReadOnlyList<CookieAttempt>> BuildAttemptsAsync(
        string url,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        cancellationToken.ThrowIfCancellationRequested();

        var platform = MediaPlatformResolver.Resolve(url);
        if (AllowCredentials?.Invoke(url) == false)
            return [new CookieAttempt(CookieSourceKind.Anonymous, platform)];

        var attempts = new List<CookieAttempt>();

        if (await _vault.ExistsAsync(platform.StorageKey, cancellationToken)
            || HasLegacyCookieForPlatform(platform, url))
        {
            attempts.Add(new CookieAttempt(CookieSourceKind.LegacyScoped, platform));
        }

        if (!_config.Config.SmartCookieEnabled)
            return PlaceAnonymousAttempt(attempts, platform);

        // Share only concurrent discovery for this platform. Always re-evaluate the
        // current health snapshot, vault and access policy on every new attempt plan.
        var key = platform.StorageKey;
        var evidence = await _detections.RunAsync(key, token => DetectAsync(platform, token), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var successes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in _health.Snapshot())
        {
            if (record.PlatformId != key || record.Source != CookieSourceKind.Browser
                || string.IsNullOrWhiteSpace(record.SourceId))
                continue;

            if (record.LastSuccessUtc is { } success && record.ConsecutiveFailures == 0
                && !(record.LastFailureUtc > success) && success >= successes.GetValueOrDefault(record.SourceId))
                successes[record.SourceId] = success;

            if (record.LastFailureCategory is CookieFailureCategory.CookieDecryptFailed or CookieFailureCategory.CookieStoreLocked
                && record.LastFailureUtc is { } failure && !(record.LastSuccessUtc >= failure))
                unreadable.Add(record.SourceId);
        }

        bool Detected(BrowserProfile profile) => evidence.Detected.Contains(profile.StableId);
        DateTime Succeeded(BrowserProfile profile) => successes.GetValueOrDefault(profile.StableId);

        var youtube = platform.Id == "youtube";
        var ranked = youtube
            ? evidence.Profiles.OrderByDescending(Succeeded).ThenByDescending(Detected)
                .ThenBy(profile => unreadable.Contains(profile.StableId))
            : evidence.Profiles.OrderByDescending(Detected).ThenByDescending(Succeeded);

        // YouTube tries known working/logged-in profiles before anonymous access.
        var preferred = new List<CookieAttempt>();
        foreach (var profile in ranked.ThenByDescending(p => p.IsDefaultBrowser)
                     .ThenByDescending(p => p.LastActivityUtc)
                     .ThenBy(p => p.BrowserName, StringComparer.Ordinal)
                     .ThenBy(p => p.DisplayName, StringComparer.Ordinal))
        {
            var target = youtube && (successes.ContainsKey(profile.StableId) || Detected(profile))
                ? preferred : attempts;
            target.Add(new CookieAttempt(CookieSourceKind.Browser, platform, profile));
        }
        PlaceAnonymousAttempt(attempts, platform);
        if (preferred.Count > 0)
            attempts.InsertRange(0, preferred);
        return attempts;
    }

    private sealed record BrowserEvidence(IReadOnlyList<BrowserProfile> Profiles, HashSet<string> Detected);

    private async Task<BrowserEvidence> DetectAsync(MediaPlatformDefinition platform, CancellationToken ct)
    {
        var profiles = _profiles.Discover();
        var detected = new HashSet<string>(StringComparer.Ordinal);
        if (profiles.Count > 0)
        {
            try
            {
                var login = await _browserLoginDetector.DetectAsync(profiles, [platform], ct);
                if (platform.Id == "youtube")
                    detected.UnionWith(login.GetProfiles(platform.StorageKey).Select(p => p.StableId));
                else if (login.TryGetProfile(platform.StorageKey, out var profile))
                    detected.Add(profile.StableId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine($"[CookieCoordinator] Browser login detection failed: {ex.GetType().Name}");
            }
        }
        return new BrowserEvidence(profiles, detected);
    }

    private static List<CookieAttempt> PlaceAnonymousAttempt(
        List<CookieAttempt> attempts,
        MediaPlatformDefinition platform)
    {
        var anonymous = new CookieAttempt(CookieSourceKind.Anonymous, platform);
        if (platform.AnonymousFirst)
            attempts.Insert(0, anonymous);
        else
            attempts.Add(anonymous);

        return attempts;
    }

    public async Task<CookieArgumentLease> AcquireArgumentsAsync(
        CookieAttempt attempt,
        string url,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        cancellationToken.ThrowIfCancellationRequested();

        if (attempt.Source == CookieSourceKind.Anonymous)
            return CookieArgumentLease.Empty;
        if (AllowCredentials?.Invoke(url) == false)
            throw new InvalidOperationException("当前请求仅允许匿名访问。");
        ValidateAttemptMatchesUrl(attempt, url);
        if (attempt.Source == CookieSourceKind.Browser)
        {
            var profile = attempt.BrowserProfile
                ?? throw new ArgumentException(
                    "A browser Cookie attempt requires a browser profile.",
                    nameof(attempt));
            return CookieArgumentLease.Browser(profile.YtDlpArgument);
        }

        if (attempt.Source == CookieSourceKind.LegacyScoped)
        {
            var content = await _vault.LoadAsync(attempt.Platform.StorageKey, cancellationToken);
            if (string.IsNullOrWhiteSpace(content)
                && HasLegacyCookieForPlatform(attempt.Platform, url))
            {
                content = _config.Config.CookieContent;
            }

            if (string.IsNullOrWhiteSpace(content))
                return CookieArgumentLease.Empty;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("A valid HTTP media URL is required.", nameof(url));
            }

            var fileLease = await CookieFileLease.CreateLegacyAsync(
                content,
                attempt.Platform,
                uri.Host,
                _temporaryDirectory,
                cancellationToken);
            return CookieArgumentLease.File(fileLease);
        }

        if (attempt.Source == CookieSourceKind.ManagedSession)
        {
            var storageKey = attempt.Platform.StorageKey;
            CookieStorageKey.ValidatePlatformId(storageKey);
            var cookies = await _managedRequests.RunAsync(storageKey,
                token => _managedLogin.GetCookiesAsync(attempt.Platform, token), cancellationToken);
            if (cookies.Count == 0)
                return CookieArgumentLease.Empty;

            var fileLease = await CookieFileLease.CreateCookiesAsync(
                cookies,
                attempt.Platform,
                _temporaryDirectory,
                cancellationToken);
            return CookieArgumentLease.File(fileLease);
        }

        throw new NotSupportedException($"Cookie source '{attempt.Source}' is not implemented.");
    }

    private static void ValidateAttemptMatchesUrl(CookieAttempt attempt, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("A valid HTTP media URL is required.", nameof(url));
        }

        var resolved = MediaPlatformResolver.Resolve(url);
        var matches = string.Equals(
                          attempt.Platform.Id,
                          resolved.Id,
                          StringComparison.Ordinal)
                      && (resolved.Id != "generic"
                          || attempt.Platform.CookieDomains.Any(domain =>
                              MediaPlatformResolver.HostMatches(uri.Host, domain)));
        if (!matches)
        {
            throw new ArgumentException(
                "The Cookie attempt platform does not match the media URL.",
                nameof(attempt));
        }
    }

    private bool HasLegacyCookieForPlatform(
        MediaPlatformDefinition platform,
        string url)
    {
        var content = _config.Config.CookieContent;
        if (string.IsNullOrWhiteSpace(content))
            return false;
        if (string.Equals(
                _config.Config.LegacyCookiePlatform,
                platform.StorageKey,
                StringComparison.Ordinal))
        {
            return true;
        }
        if (!CookieFileSerializer.HasExplicitDomainRows(content)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var lines = CookieFileSerializer.BuildScopedLines(
            content,
            platform,
            uri.Host);
        return lines.Skip(3).Any();
    }

    public async Task<CookieFailure> ClassifyAndRecordFailureAsync(
        CookieAttempt attempt,
        IEnumerable<string> lines,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(lines);
        var failure = CookieFailureClassifier.Classify(attempt.Platform.Id, lines);
        try
        {
            await TryPersistAsync(() => _health.RecordFailureAsync(attempt.Platform.StorageKey,
                attempt.Source, attempt.BrowserProfile, failure.Category, cancellationToken), cancellationToken);
        }
        finally
        {
            if (attempt.Source == CookieSourceKind.ManagedSession)
                _managedRequests.Clear(attempt.Platform.StorageKey);
        }
        return failure;
    }

    public async Task RecordSuccessAsync(CookieAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (attempt.Source == CookieSourceKind.LegacyScoped && !string.IsNullOrWhiteSpace(_config.Config.CookieContent))
            await TryPersistAsync(() => _config.CompleteLegacyCookieMigrationAsync(
                attempt.Platform.StorageKey, _vault, cancellationToken), cancellationToken);
        await TryPersistAsync(() => _health.RecordSuccessAsync(attempt.Platform.StorageKey,
            attempt.Source, attempt.BrowserProfile, cancellationToken), cancellationToken);
    }

    // Health reporting and migration must not turn a successful media transfer into a failure.
    private static async Task TryPersistAsync(Func<Task> persist, CancellationToken ct)
    {
        try
        {
            await persist();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"[CookieCoordinator] Failed to persist metadata: {ex.GetType().Name}");
        }
    }

    public async Task ClearPlatformSessionAsync(
        MediaPlatformDefinition platform,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        CookieStorageKey.ValidatePlatformId(platform.StorageKey);
        cancellationToken.ThrowIfCancellationRequested();
        _managedRequests.Clear(platform.StorageKey);
        _detections.Clear(platform.StorageKey);
        await _managedLogin.ClearAsync(platform.StorageKey, cancellationToken);
        await _vault.DeleteAsync(platform.StorageKey, cancellationToken);
        await _health.ClearPlatformAsync(platform.StorageKey, cancellationToken);
    }
}

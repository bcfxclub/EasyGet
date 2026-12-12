using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EasyGet.Models;
using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>
/// JSON 配置文件管理服务
/// </summary>
public class ConfigService : IAppSettings
{
    internal const string LegacyUnscopedCookieStorageKey = "legacy-unscoped";
    internal static readonly string[] SupportedDouyinTemplateVariableNames = DouyinOptions.TemplateVariableNames;

    private static readonly string DefaultConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyGet");

    private static readonly string ConfigDir = DefaultConfigDir;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private AppConfig _config = new();
    private readonly string _configDir;
    private readonly string _configFile;
    private readonly string _backupFile;
    private readonly string _lockFile;
    private readonly ISecretProtector _migrationProtector;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public ConfigService()
        : this(DefaultConfigDir, new DpapiSecretProtector())
    {
    }

    internal ConfigService(string configDir)
        : this(configDir, new DpapiSecretProtector())
    {
    }

    internal ConfigService(string configDir, ISecretProtector migrationProtector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDir);
        ArgumentNullException.ThrowIfNull(migrationProtector);
        _configDir = configDir;
        _configFile = Path.Combine(_configDir, "config.json");
        _backupFile = Path.Combine(_configDir, "config.backup.json");
        _lockFile = Path.Combine(_configDir, ".config.lock");
        _migrationProtector = migrationProtector;
    }

    /// <summary>当前配置</summary>
    public AppConfig Config => _config;

    /// <summary>默认下载目录在任意页面被修改时触发。</summary>
    public event Action<string>? DefaultDownloadPathChanged;

    /// <summary>当前合集目的地在任意页面被修改时触发；空值表示临时下载。</summary>
    public event Action<string>? SelectedCollectionDirectoryChanged;

    /// <summary>用户保存的合集目录列表发生变化时触发。</summary>
    public event Action? CollectionDirectoriesChanged;

    /// <summary>当前配置及关联应用数据的根目录。</summary>
    public string ConfigDirectory => _configDir;

    internal string ToolsDirectory => Path.Combine(_configDir, "tools");

    /// <summary>Read only. A separate agent profile may narrow, but never widen, the user's login policy.</summary>
    internal static async Task<ConfigService> ReadSnapshotAsync(CancellationToken token, string? home = null)
    {
        if (string.IsNullOrWhiteSpace(home))
            return await ReadSnapshotCoreAsync(DefaultConfigDir, token);
        if (!Path.IsPathFullyQualified(home) || home.Length < 3 || !char.IsAsciiLetter(home[0]) || home[1] != ':')
            throw new ArgumentException("EASYGET_AGENT_HOME must be an absolute local directory.", nameof(home));

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        var snapshot = await ReadSnapshotCoreAsync(directory, token);
        if (!directory.Equals(DefaultConfigDir, StringComparison.OrdinalIgnoreCase) && snapshot.Config.AgentUseLocalSessions)
        {
            var policy = await ReadSnapshotCoreAsync(DefaultConfigDir, token);
            snapshot.Config.AgentUseLocalSessions &= policy.Config.AgentUseLocalSessions;
            snapshot.Config.SmartCookieEnabled &= policy.Config.SmartCookieEnabled;
        }
        return snapshot;
    }

    private static async Task<ConfigService> ReadSnapshotCoreAsync(string directory, CancellationToken token)
    {
        var snapshot = new ConfigService(directory);
        var primary = await TryReadConfigAsync(snapshot._configFile, token);
        var backup = await TryReadConfigAsync(snapshot._backupFile, token);
        snapshot._config = SelectConfigCandidate(primary, backup)?.Config ?? new AppConfig();
        NormalizeRuntimeConfig(snapshot._config);
        if (primary is null && (File.Exists(snapshot._configFile) || File.Exists(snapshot._backupFile)))
            snapshot.Config.AgentUseLocalSessions = false;
        if (primary != null)
        {
            snapshot.Config.AgentUseLocalSessions &= primary.Config.AgentUseLocalSessions;
            snapshot.Config.SmartCookieEnabled &= primary.Config.SmartCookieEnabled;
        }
        // Only scoped entries in the platform vault are eligible for unattended use.
        snapshot._config.CookieContent = "";
        snapshot._config.LegacyCookiePlatform = "";
        return snapshot;
    }

    public string UpdateDefaultDownloadPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalizedPath = Path.GetFullPath(path.Trim());
        var changed = !string.Equals(
            _config.DefaultDownloadPath,
            normalizedPath,
            StringComparison.Ordinal);
        _config.DefaultDownloadPath = normalizedPath;
        if (!changed)
            return normalizedPath;

        var handlers = DefaultDownloadPathChanged;
        if (handlers is null)
            return normalizedPath;

        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(normalizedPath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ConfigService] Download path subscriber failed: {ex.Message}");
            }
        }

        return normalizedPath;
    }

    public Task<bool> UpdateDefaultDownloadPathAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        UpdateDefaultDownloadPath(path);
        return SaveAsync(cancellationToken);
    }

    public string UpdateSelectedCollectionDirectory(string? path)
    {
        var normalizedPath = DownloadDirectories.NormalizeOptional(path);
        if (normalizedPath.Length > 0
            && !_config.CollectionDirectories.Any(existing =>
                DownloadDirectories.AreEqual(existing, normalizedPath)))
        {
            _config.CollectionDirectories.Add(normalizedPath);
            InvokeSafely(CollectionDirectoriesChanged, "collection directories");
        }

        if (DownloadDirectories.AreEqual(_config.SelectedCollectionDirectory, normalizedPath))
            return normalizedPath;

        _config.SelectedCollectionDirectory = normalizedPath;
        InvokeSafely(
            SelectedCollectionDirectoryChanged,
            normalizedPath,
            "download destination");
        return normalizedPath;
    }

    public Task<bool> UpdateSelectedCollectionDirectoryAsync(
        string? path,
        CancellationToken cancellationToken = default)
    {
        UpdateSelectedCollectionDirectory(path);
        return SaveAsync(cancellationToken);
    }

    public async Task<bool> RegisterCollectionDirectoryAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalizedPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(path.Trim()));
        if (!_config.CollectionDirectories.Any(existing => DownloadDirectories.AreEqual(existing, normalizedPath)))
        {
            _config.CollectionDirectories.Add(normalizedPath);
            InvokeSafely(CollectionDirectoriesChanged, "collection directories");
        }

        return await SaveAsync(cancellationToken);
    }

    /// <summary>
    /// 加载配置（如果配置文件不存在则使用默认值）
    /// </summary>
    public async Task LoadAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            var primary = await TryReadConfigAsync(_configFile, CancellationToken.None);
            var backup = await TryReadConfigAsync(_backupFile, CancellationToken.None);
            var selected = SelectConfigCandidate(primary, backup);
            _config = selected?.Config ?? new AppConfig();

            NormalizeRuntimeConfig(_config);

            if (string.IsNullOrWhiteSpace(_config.CookieContent))
            {
                try
                {
                    var quarantinedCookie = await new PlatformCookieVault(
                            _configDir,
                            _migrationProtector)
                        .LoadAsync(
                            LegacyUnscopedCookieStorageKey,
                            CancellationToken.None);
                    if (!string.IsNullOrWhiteSpace(quarantinedCookie))
                    {
                        _config.CookieContent = quarantinedCookie;
                        _config.LegacyCookiePlatform = "";
                    }
                }
                catch (Exception ex) when (ex is IOException
                                           or UnauthorizedAccessException
                                           or CryptographicException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ConfigService] Encrypted legacy Cookie restore failed: {ex.Message}");
                }
            }

            TryEnsureDownloadDirectory(_config.DefaultDownloadPath);

            var recoveredFromBackup = backup is not null
                                      && ReferenceEquals(selected, backup)
                                      && !ReferenceEquals(primary, backup);
            var shouldUpgradePrimary = ReferenceEquals(selected, primary)
                                       && primary is not null
                                       && (!primary.HasExplicitVersion
                                           || primary.ExplicitVersion < AppConfig.CurrentConfigVersion)
                                       && string.IsNullOrWhiteSpace(_config.CookieContent);
            if ((recoveredFromBackup || shouldUpgradePrimary)
                && string.IsNullOrWhiteSpace(_config.CookieContent))
            {
                try
                {
                    Directory.CreateDirectory(_configDir);
                    await using var configLock = await AcquireConfigLockAsync(CancellationToken.None);
                    await PersistConfigFilesCoreAsync(
                        createBackupFromPrimary: shouldUpgradePrimary,
                        ensureBackup: false,
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ConfigService] Config recovery rewrite failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ConfigService] Load failed: {ex.Message}");
            _config = new AppConfig();
            NormalizeRuntimeConfig(_config);
            TryEnsureDownloadDirectory(_config.DefaultDownloadPath);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// 保存配置到文件
    /// </summary>
    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            NormalizeRuntimeConfig(_config);
            Directory.CreateDirectory(_configDir);
            await using var configLock = await AcquireConfigLockAsync(cancellationToken);

            var migrationPersistedConfig = false;
            if (!string.IsNullOrWhiteSpace(_config.CookieContent))
            {
                try
                {
                    var vault = new PlatformCookieVault(_configDir, _migrationProtector);
                    if (CookieFileSerializer.HasExplicitDomainRows(_config.CookieContent)
                        || !string.IsNullOrWhiteSpace(_config.LegacyCookiePlatform))
                    {
                        migrationPersistedConfig = await CompleteLegacyCookieMigrationCoreAsync(
                            _config.LegacyCookiePlatform,
                            vault,
                            cancellationToken);
                    }
                    else
                    {
                        await vault.SaveAsync(
                            LegacyUnscopedCookieStorageKey,
                            _config.CookieContent,
                            cancellationToken);
                        _config.CookieContent = "";
                        _config.LegacyCookiePlatform = "";
                        _config.ConfigVersion = AppConfig.CurrentConfigVersion;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[ConfigService] Cookie migration during save failed: {ex.Message}");
                }
            }

            if (!migrationPersistedConfig)
            {
                await PersistConfigFilesCoreAsync(
                    createBackupFromPrimary: true,
                    ensureBackup: false,
                    cancellationToken);
            }

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ConfigService] Save failed: {ex.Message}");
            return false;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public async Task CompleteLegacyCookieMigrationAsync(
        string platformId,
        PlatformCookieVault vault,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vault);
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(_config.CookieContent))
                return;

            Directory.CreateDirectory(_configDir);
            await using var configLock = await AcquireConfigLockAsync(cancellationToken);
            await CompleteLegacyCookieMigrationCoreAsync(
                platformId,
                vault,
                cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task<bool> CompleteLegacyCookieMigrationCoreAsync(
        string platformId,
        PlatformCookieVault vault,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_config.CookieContent))
            return false;

        var originalContent = _config.CookieContent;
        var originalPlatform = _config.LegacyCookiePlatform;
        var originalVersion = _config.ConfigVersion;
        var originalJson = JsonSerializer.Serialize(_config, JsonOptions);
        var scopedContents = new List<(string StorageKey, string Content)>();
        if (CookieFileSerializer.HasExplicitDomainRows(originalContent))
        {
            foreach (var platform in MediaPlatformResolver.KnownPlatforms)
            {
                var targetHost = platform.CookieDomains.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(targetHost))
                    continue;

                var lines = CookieFileSerializer.BuildScopedLines(
                    originalContent,
                    platform,
                    targetHost);
                if (!lines.Skip(3).Any())
                    continue;

                scopedContents.Add((
                    platform.StorageKey,
                    string.Join(Environment.NewLine, lines)));
            }

            if (scopedContents.Count == 0)
                return false;
        }
        else
        {
            CookieStorageKey.ValidatePlatformId(platformId);
            if (!string.Equals(originalPlatform, platformId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "旧版 Cookie 尚未明确绑定到当前平台，无法安全迁移。");
            }

            scopedContents.Add((platformId, originalContent));
        }

        byte[]? plaintext = null;
        byte[]? encrypted = null;
        try
        {
            foreach (var scopedContent in scopedContents)
            {
                if (await vault.ExistsAsync(scopedContent.StorageKey, cancellationToken))
                    continue;

                await vault.SaveAsync(
                    scopedContent.StorageKey,
                    scopedContent.Content,
                    cancellationToken);
            }

            plaintext = Encoding.UTF8.GetBytes(originalJson);
            encrypted = _migrationProtector.Protect(plaintext);
            await WriteBytesAtomicallyAsync(
                Path.Combine(_configDir, "config.cookie-migration.backup.bin"),
                encrypted,
                restrictToCurrentUser: true,
                cancellationToken);

            _config.CookieContent = "";
            _config.LegacyCookiePlatform = "";
            _config.ConfigVersion = AppConfig.CurrentConfigVersion;
            await PersistConfigFilesCoreAsync(
                createBackupFromPrimary: true,
                ensureBackup: true,
                cancellationToken);
            try
            {
                await vault.DeleteAsync(
                    LegacyUnscopedCookieStorageKey,
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.Security.SecurityException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ConfigService] Legacy Cookie quarantine cleanup failed: {ex.Message}");
            }
        }
        catch
        {
            _config.CookieContent = originalContent;
            _config.LegacyCookiePlatform = originalPlatform;
            _config.ConfigVersion = originalVersion;
            throw;
        }
        finally
        {
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null)
                CryptographicOperations.ZeroMemory(encrypted);
        }

        return true;
    }

    /// <summary>
    /// 获取 tools 目录（用于存放 yt-dlp / ffmpeg）
    /// </summary>
    public static string GetToolsDirectory()
    {
        var dir = Path.Combine(ConfigDir, "tools");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SerializeWithoutPlaintextCookie(AppConfig config)
    {
        var root = JsonSerializer.SerializeToNode(config, JsonOptions) as JsonObject
                   ?? throw new JsonException("The application config could not be serialized.");
        root["cookieContent"] = "";
        root["legacyCookiePlatform"] = "";
        return root.ToJsonString(JsonOptions);
    }

    private async Task PersistConfigFilesCoreAsync(
        bool createBackupFromPrimary,
        bool ensureBackup,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configJson = SerializeWithoutPlaintextCookie(_config);
        ValidateSerializedConfig(configJson);

        var primary = createBackupFromPrimary
            ? await TryReadConfigAsync(_configFile, cancellationToken)
            : null;
        if (primary is not null)
        {
            var existingBackup = await TryReadConfigAsync(_backupFile, cancellationToken);
            if (existingBackup is null
                || ReferenceEquals(
                    SelectConfigCandidate(primary, existingBackup),
                    primary))
            {
                var backupJson = SerializeWithoutPlaintextCookie(primary.Config);
                ValidateSerializedConfig(backupJson);
                await WriteTextAtomicallyAsync(_backupFile, backupJson, cancellationToken);
            }
        }
        else if (ensureBackup
                 && await TryReadConfigAsync(_backupFile, cancellationToken) is null)
        {
            await WriteTextAtomicallyAsync(_backupFile, configJson, cancellationToken);
        }

        await WriteTextAtomicallyAsync(_configFile, configJson, cancellationToken);
    }

    private static void ValidateSerializedConfig(string json)
    {
        if (JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) is null)
            throw new JsonException("The serialized application config is empty.");
    }

    private static async Task<ConfigCandidate?> TryReadConfigAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (config is null)
                return null;

            var hasExplicitVersion = false;
            var explicitVersion = 0;
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!string.Equals(
                            property.Name,
                            "configVersion",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    hasExplicitVersion = true;
                    if (property.Value.ValueKind == JsonValueKind.Number)
                        property.Value.TryGetInt32(out explicitVersion);
                    else if (property.Value.ValueKind == JsonValueKind.String)
                        int.TryParse(property.Value.GetString(), out explicitVersion);
                    break;
                }
            }

            return new ConfigCandidate(config, hasExplicitVersion, explicitVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or System.Security.SecurityException
                                   or JsonException
                                   or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[ConfigService] Ignoring unreadable config '{Path.GetFileName(path)}': {ex.Message}");
            return null;
        }
    }

    private static ConfigCandidate? SelectConfigCandidate(
        ConfigCandidate? primary,
        ConfigCandidate? backup)
    {
        if (primary is null)
            return backup;
        if (backup is null)
            return primary;
        if (backup.HasExplicitVersion
            && (!primary.HasExplicitVersion
                || backup.ExplicitVersion > primary.ExplicitVersion))
        {
            return backup;
        }

        return primary;
    }

    private async Task<FileStream> AcquireConfigLockAsync(
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 100;
        Directory.CreateDirectory(_configDir);
        IOException? lastError = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    _lockFile,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (attempt + 1 < maxAttempts)
                    await Task.Delay(50, cancellationToken);
            }
        }

        throw new IOException("Timed out while waiting to save the application config.", lastError);
    }

    private static Task WriteTextAtomicallyAsync(
        string destinationPath,
        string content,
        CancellationToken cancellationToken)
        => WriteBytesAtomicallyAsync(
            destinationPath,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content),
            restrictToCurrentUser: false,
            cancellationToken);

    private static async Task WriteBytesAtomicallyAsync(
        string destinationPath,
        byte[] content,
        bool restrictToCurrentUser,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destinationPath)
                        ?? throw new ArgumentException(
                            "A destination directory is required.",
                            nameof(destinationPath));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            if (restrictToCurrentUser)
                CookieFilePermissions.RestrictToCurrentUser(temporaryPath);
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or System.Security.SecurityException)
        {
        }
    }

    private static void TryEnsureDownloadDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or System.Security.SecurityException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[ConfigService] Download directory is currently unavailable: {ex.Message}");
        }
    }

    private sealed class ConfigCandidate(
        AppConfig config,
        bool hasExplicitVersion,
        int explicitVersion)
    {
        public AppConfig Config { get; } = config;
        public bool HasExplicitVersion { get; } = hasExplicitVersion;
        public int ExplicitVersion { get; } = explicitVersion;
    }

    internal static void NormalizeRuntimeConfig(AppConfig config)
    {
        AppConfigNormalizer.Normalize(config, new AppConfig());
        // Legacy scope must match the same platform key rules used by the local vault.
        config.LegacyCookiePlatform = NormalizeLegacyCookiePlatform(config.LegacyCookiePlatform);
    }

    internal static string NormalizeDouyinMode(string? value, string defaultValue = "post")
        => DouyinOptions.NormalizeMode(value, defaultValue);

    internal static string NormalizeDouyinAuthorDirectoryMode(string? value, string defaultValue = "nickname")
        => DouyinOptions.NormalizeAuthorDirectoryMode(value, defaultValue);

    internal static string NormalizeDouyinTemplate(string? value)
        => DouyinOptions.NormalizeTemplate(value);

    private static void InvokeSafely(Action? handlers, string eventName)
    {
        if (handlers is null)
            return;

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ConfigService] {eventName} subscriber failed: {ex.Message}");
            }
        }
    }

    private static void InvokeSafely(
        Action<string>? handlers,
        string value,
        string eventName)
    {
        if (handlers is null)
            return;

        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(value);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ConfigService] {eventName} subscriber failed: {ex.Message}");
            }
        }
    }

    private static string NormalizeLegacyCookiePlatform(string? value)
    {
        var candidate = value?.Trim().ToLowerInvariant() ?? "";
        if (candidate.Length == 0)
            return "";

        try
        {
            CookieStorageKey.ValidatePlatformId(candidate);
            return candidate;
        }
        catch (ArgumentException)
        {
            return "";
        }
    }
}

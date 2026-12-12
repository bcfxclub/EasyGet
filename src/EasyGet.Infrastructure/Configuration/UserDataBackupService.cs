using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace EasyGet.Services;

public sealed class UserDataBackupPaths(
    string historyDatabasePath,
    string settingsFilePath,
    string safetyBackupDirectory,
    string workingDirectory)
{
    public string HistoryDatabasePath { get; } = NormalizeFilePath(historyDatabasePath, nameof(historyDatabasePath));
    public string SettingsFilePath { get; } = NormalizeFilePath(settingsFilePath, nameof(settingsFilePath));
    public string SafetyBackupDirectory { get; } = NormalizeDirectoryPath(safetyBackupDirectory, nameof(safetyBackupDirectory));
    public string WorkingDirectory { get; } = NormalizeDirectoryPath(workingDirectory, nameof(workingDirectory));

    public static UserDataBackupPaths FromConfigDirectory(
        string configDirectory,
        string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        var root = Path.GetFullPath(configDirectory);
        return new UserDataBackupPaths(
            Path.Combine(root, "history.db"),
            Path.Combine(root, "config.json"),
            Path.Combine(root, "backups"),
            workingDirectory ?? Path.Combine(Path.GetTempPath(), "EasyGet", "backup-work"));
    }

    private static string NormalizeFilePath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        var fullPath = Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(fullPath)))
            throw new ArgumentException("A file path is required.", parameterName);
        return fullPath;
    }

    private static string NormalizeDirectoryPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        return Path.GetFullPath(path);
    }
}

public sealed record UserDataBackupPreview(
    DateTimeOffset CreatedUtc,
    long HistoryDatabaseBytes,
    long HistoryRecordCount,
    IReadOnlyList<string> IncludedSettingNames,
    IReadOnlyList<string> ExplicitlyExcludedData);

public sealed record UserDataBackupValidationResult(
    bool IsValid,
    UserDataBackupPreview? Preview,
    IReadOnlyList<string> Errors);

public sealed record UserDataRestoreResult(
    UserDataBackupPreview RestoredBackup,
    string? SafetyBackupPath);

/// <summary>
/// Creates and restores a deliberately narrow user-data archive. Credentials and
/// browser/login state are excluded by construction rather than redacted later.
/// </summary>
public sealed class UserDataBackupService(
    UserDataBackupPaths paths,
    Func<DateTimeOffset>? utcNow = null)
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestEntryName = "manifest.json";
    public const string HistoryEntryName = "data/history.db";
    public const string SettingsEntryName = "settings/settings.json";

    private const long MaxManifestBytes = 256 * 1024;
    private const long MaxSettingsBytes = 2 * 1024 * 1024;
    private const long MaxHistoryBytes = 8L * 1024 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly string[] ExcludedDataCategories =
    [
        "Cookie content and browser-derived credentials",
        "Managed login sessions and browser profiles",
        "Telegram API credentials, phone number, and session files",
        "Proxy addresses that may contain credentials"
    ];

    private static readonly HashSet<string> AllowedSettings = BuildAllowedSettings();
    private static readonly HashSet<string> AllowedStringArraySettings =
    [
        JsonNamingPolicy.CamelCase.ConvertName(nameof(AppConfig.CollectionDirectories))
    ];

    private readonly UserDataBackupPaths _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

    private sealed class Workspace(string root, string operation) : IDisposable
    {
        private readonly string _path = Directory.CreateDirectory(Path.Combine(root, $"{operation}-{Guid.NewGuid():N}")).FullName;
        public string Database => Path.Combine(_path, "history.db");
        public void Dispose() => StorageFiles.TryDeleteDirectory(_path);
    }

    public async Task<UserDataBackupPreview> CreateBackupAsync(
        string backupPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        if (!File.Exists(_paths.HistoryDatabasePath))
            throw new FileNotFoundException("The history database does not exist.", _paths.HistoryDatabasePath);

        var destination = Path.GetFullPath(backupPath);
        var parent = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("The backup path must include a directory.", nameof(backupPath));
        Directory.CreateDirectory(parent);
        using var work = new Workspace(_paths.WorkingDirectory, "create");
        var temp = Path.Combine(parent, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.partial");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await CopyDatabaseAsync(_paths.HistoryDatabasePath, work.Database, SqliteOpenMode.ReadWriteCreate, cancellationToken);
            var settings = await CreateSafeSettingsSnapshotAsync(cancellationToken);
            await CreateArchiveAsync(temp, work.Database, settings, cancellationToken);
            var validation = await ValidateBackupAsync(temp, cancellationToken);
            if (!validation.IsValid || validation.Preview is null)
                throw new InvalidDataException("The generated backup failed validation: " + string.Join("; ", validation.Errors));

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
            return validation.Preview;
        }
        finally
        {
            StorageFiles.TryDeleteFile(temp);
        }
    }

    public async Task<UserDataBackupValidationResult> ValidateBackupAsync(
        string backupPath, CancellationToken cancellationToken = default)
    {
        using var work = new Workspace(_paths.WorkingDirectory, "validate");
        return (await StageAsync(backupPath, work.Database, cancellationToken)).Validation;
    }

    public async Task<UserDataBackupPreview> PreviewBackupAsync(
        string backupPath, CancellationToken cancellationToken = default)
        => RequireValid(await ValidateBackupAsync(backupPath, cancellationToken));

    private static UserDataBackupPreview RequireValid(UserDataBackupValidationResult result)
        => result.IsValid && result.Preview is not null ? result.Preview
            : throw new InvalidDataException("The backup is not valid: " + string.Join("; ", result.Errors));

    public Task<UserDataRestoreResult> RestoreBackupAsync(
        string backupPath, CancellationToken cancellationToken = default)
        => RestoreWithConfigAsync(backupPath, new ConfigService(Path.GetDirectoryName(_paths.SettingsFilePath)!),
            cancellationToken);

    internal async Task<UserDataRestoreResult> RestoreWithConfigAsync(
        string backupPath, ConfigService config, CancellationToken cancellationToken = default)
    {
        if (!DownloadDirectories.AreEqual(config.ConfigDirectory, Path.GetDirectoryName(_paths.SettingsFilePath)))
            throw new InvalidOperationException("备份与本机配置目录不匹配。");
        // Restore the same bytes that passed validation. Never reopen a potentially replaced archive.
        using var work = new Workspace(_paths.WorkingDirectory, "restore");
        var staged = await StageAsync(backupPath, work.Database, cancellationToken);
        var preview = RequireValid(staged.Validation);
        string? safetyPath = null;
        if (File.Exists(_paths.HistoryDatabasePath))
        {
            safetyPath = Path.Combine(_paths.SafetyBackupDirectory,
                $"EasyGet-before-restore-{_utcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
            await CreateBackupAsync(safetyPath, cancellationToken);
        }

        await config.RestoreSettingsAsync(staged.Settings!, () => ReadSettingsAsync(cancellationToken),
            merged => ReplaceUserDataAsync(work.Database, SerializeJsonObject(merged), cancellationToken),
            cancellationToken);
        return new UserDataRestoreResult(preview, safetyPath);
    }

    private static async Task<(UserDataBackupValidationResult Validation, JsonObject? Settings)> StageAsync(
        string path, string stagedHistory, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var errors = new List<string>();
        try
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("The backup file does not exist.");
            await using var input = StorageFiles.OpenRead(path);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                if (!entries.TryAdd(entry.FullName, entry))
                    errors.Add($"Archive entry '{entry.FullName}' occurs more than once.");
                if (entry.FullName is not (ManifestEntryName or HistoryEntryName or SettingsEntryName))
                    errors.Add($"Archive contains unexpected entry '{entry.FullName}'.");
            }
            foreach (var required in new[] { ManifestEntryName, HistoryEntryName, SettingsEntryName })
                if (!entries.ContainsKey(required))
                    errors.Add($"Archive is missing required entry '{required}'.");
            if (errors.Count > 0)
                return (new(false, null, errors), null);

            var history = entries[HistoryEntryName];
            var settings = entries[SettingsEntryName];
            var manifest = JsonSerializer.Deserialize<BackupManifest>(
                await ReadEntryBytesAsync(entries[ManifestEntryName], MaxManifestBytes, token), JsonOptions)
                ?? throw new InvalidDataException("The backup manifest is empty.");
            ValidateEntrySize(history, MaxHistoryBytes, errors);
            ValidateEntrySize(settings, MaxSettingsBytes, errors);
            ValidateManifest(manifest, history, settings, errors);
            if (errors.Count > 0)
                return (new(false, null, errors), null);

            var bytes = await ReadEntryBytesAsync(settings, MaxSettingsBytes, token);
            if (!FixedTimeHashEquals(ComputeHash(bytes), manifest.Settings.Sha256))
                errors.Add("The settings checksum does not match the manifest.");
            var safe = JsonNode.Parse(bytes) as JsonObject
                ?? throw new InvalidDataException("The safe settings entry must contain a JSON object.");
            var names = ValidateSafeSettings(safe, errors);
            if (errors.Count > 0)
                return (new(false, null, errors), null);

            await using (var source = history.Open())
            await using (var target = StorageFiles.CreateNew(stagedHistory))
            {
                var actual = await CopyAndHashAsync(source, target, history.Length, token);
                if (!FixedTimeHashEquals(actual.Sha256, manifest.History.Sha256))
                    throw new InvalidDataException("The history database checksum does not match the manifest.");
            }
            var count = await ValidateHistoryDatabaseAsync(stagedHistory, token);
            var preview = new UserDataBackupPreview(manifest.CreatedUtc, history.Length, count,
                names, manifest.ExplicitlyExcludedData.ToArray());
            return (new(true, preview, []), safe);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or SqliteException
                                   or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            errors.Add(ex.Message);
            return (new(false, null, errors), null);
        }
    }

    private static void ValidateManifest(
        BackupManifest manifest,
        ZipArchiveEntry historyEntry,
        ZipArchiveEntry settingsEntry,
        ICollection<string> errors)
    {
        if (manifest.FormatVersion != CurrentFormatVersion)
            errors.Add($"Unsupported backup format version {manifest.FormatVersion}.");
        if (!string.Equals(manifest.Product, "EasyGet", StringComparison.Ordinal))
            errors.Add("The archive was not created for EasyGet.");
        if (manifest.CreatedUtc == default)
            errors.Add("The manifest creation time is missing.");
        ValidateDescriptor(manifest.History, historyEntry, "history database", errors);
        ValidateDescriptor(manifest.Settings, settingsEntry, "settings", errors);

        var exclusions = manifest.ExplicitlyExcludedData ?? [];
        foreach (var expected in ExcludedDataCategories)
        {
            if (!exclusions.Contains(expected, StringComparer.Ordinal))
                errors.Add($"The manifest does not declare exclusion of '{expected}'.");
        }
    }

    private static void ValidateDescriptor(
        BackupFileDescriptor? descriptor,
        ZipArchiveEntry entry,
        string displayName,
        ICollection<string> errors)
    {
        if (descriptor is null)
        {
            errors.Add($"The manifest {displayName} descriptor is missing.");
            return;
        }

        if (descriptor.Size != entry.Length)
            errors.Add($"The manifest {displayName} integrity/checksum validation failed: size does not match the archive entry.");
        if (!IsSha256(descriptor.Sha256))
            errors.Add($"The manifest {displayName} checksum is invalid.");
    }

    private static void ValidateEntrySize(
        ZipArchiveEntry entry,
        long maximum,
        ICollection<string> errors)
    {
        if (entry.Length <= 0)
            errors.Add($"Archive entry '{entry.FullName}' is empty.");
        else if (entry.Length > maximum)
            errors.Add($"Archive entry '{entry.FullName}' exceeds the supported size.");
    }

    private async Task<JsonObject> ReadSettingsAsync(CancellationToken token)
    {
        var path = _paths.SettingsFilePath;
        if (!File.Exists(path) && Path.GetFileName(path).Equals("config.json", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Path.GetDirectoryName(path)!, "config.backup.json");
        if (!File.Exists(path))
            return new JsonObject();
        await using var input = StorageFiles.OpenRead(path, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > MaxSettingsBytes)
            throw new InvalidDataException("The settings file exceeds the supported backup size.");
        return await JsonNode.ParseAsync(input, cancellationToken: token) as JsonObject
            ?? throw new InvalidDataException("The settings file must contain a JSON object.");
    }

    private async Task<byte[]> CreateSafeSettingsSnapshotAsync(CancellationToken token)
    {
        var source = await ReadSettingsAsync(token);
        var byName = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in source)
            byName.TryAdd(property.Key, property.Value);

        var safe = new JsonObject();
        foreach (var name in AllowedSettings.Order(StringComparer.Ordinal))
            if (byName.TryGetValue(name, out var value))
                safe[name] = value?.DeepClone();
        return SerializeJsonObject(safe);
    }

    private static IReadOnlyList<string> ValidateSafeSettings(JsonObject root, ICollection<string> errors)
    {
        var names = new List<string>();
        foreach (var property in root)
        {
            if (!AllowedSettings.Contains(property.Key))
                errors.Add($"The safe settings entry contains unsupported property '{property.Key}'.");
            if (ContainsSensitiveKey(property.Key))
                errors.Add($"The safe settings entry contains sensitive property '{property.Key}'.");
            if (property.Value is JsonObject)
                errors.Add($"The safe setting '{property.Key}' must be a scalar value.");
            else if (property.Value is JsonArray array)
                ValidateSafeStringArray(property.Key, array, errors);
            names.Add(property.Key);
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private static void ValidateSafeStringArray(
        string propertyName,
        JsonArray values,
        ICollection<string> errors)
    {
        if (!AllowedStringArraySettings.Contains(propertyName))
        {
            errors.Add($"The safe setting '{propertyName}' must be a scalar value.");
            return;
        }

        if (values.Count > 100)
        {
            errors.Add($"The safe setting '{propertyName}' contains too many values.");
            return;
        }

        foreach (var value in values)
        {
            if (value is not JsonValue jsonValue
                || !jsonValue.TryGetValue<string>(out var text)
                || text.Length > 32_768)
            {
                errors.Add(
                    $"The safe setting '{propertyName}' must contain only valid strings.");
                return;
            }
        }
    }

    private async Task ReplaceUserDataAsync(
        string stagedHistoryPath,
        byte[] mergedSettings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var historyDirectory = Path.GetDirectoryName(_paths.HistoryDatabasePath)
            ?? throw new InvalidOperationException("The history database path has no parent directory.");
        var settingsDirectory = Path.GetDirectoryName(_paths.SettingsFilePath)
            ?? throw new InvalidOperationException("The settings path has no parent directory.");
        Directory.CreateDirectory(historyDirectory);
        Directory.CreateDirectory(settingsDirectory);

        var operationId = Guid.NewGuid().ToString("N");
        var historyReplacement = Path.Combine(historyDirectory, $".history.restore-{operationId}.tmp");
        var settingsReplacement = Path.Combine(settingsDirectory, $".settings.restore-{operationId}.tmp");
        var existingHistory = File.Exists(_paths.HistoryDatabasePath);
        ReplacementState? settingsState = null;
        try
        {
            if (!existingHistory)
                File.Move(stagedHistoryPath, historyReplacement);
            await File.WriteAllBytesAsync(settingsReplacement, mergedSettings, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            settingsState = ReplaceFile(settingsReplacement, _paths.SettingsFilePath, operationId);

            // HistoryService normally keeps the database open. Replacing its file
            // fails on Windows and can orphan a live WAL. SQLite's backup API
            // replaces the contents transactionally, rolling back if the copy fails.
            if (existingHistory)
                await Task.Run(() => CopyDatabaseAsync(stagedHistoryPath, _paths.HistoryDatabasePath,
                    SqliteOpenMode.ReadWrite, cancellationToken), cancellationToken);
            else
                File.Move(historyReplacement, _paths.HistoryDatabasePath);

            DeleteRollback(settingsState);
        }
        catch (Exception replacementError)
        {
            var rollbackErrors = new List<Exception>();
            TryRollback(settingsState, rollbackErrors);
            if (rollbackErrors.Count > 0)
            {
                throw new AggregateException(
                    "User data restore failed and one or more rollback operations also failed.",
                    [replacementError, .. rollbackErrors]);
            }

            throw;
        }
        finally
        {
            StorageFiles.TryDeleteFile(historyReplacement);
            StorageFiles.TryDeleteFile(settingsReplacement);
        }
    }

    private static ReplacementState ReplaceFile(
        string replacementPath,
        string targetPath,
        string operationId)
    {
        if (!File.Exists(targetPath))
        {
            File.Move(replacementPath, targetPath);
            return new ReplacementState(targetPath, TargetExisted: false, RollbackPath: null);
        }

        var rollbackPath = $"{targetPath}.restore-{operationId}.bak";
        File.Replace(replacementPath, targetPath, rollbackPath, ignoreMetadataErrors: true);
        return new ReplacementState(targetPath, TargetExisted: true, rollbackPath);
    }

    private static void TryRollback(
        ReplacementState? state,
        ICollection<Exception> rollbackErrors)
    {
        if (state is null)
            return;

        try
        {
            if (!state.TargetExisted)
            {
                File.Delete(state.TargetPath);
                return;
            }

            if (state.RollbackPath is null || !File.Exists(state.RollbackPath))
                throw new IOException($"Rollback copy for '{state.TargetPath}' is missing.");
            if (File.Exists(state.TargetPath))
                File.Replace(state.RollbackPath, state.TargetPath, null, ignoreMetadataErrors: true);
            else
                File.Move(state.RollbackPath, state.TargetPath);
        }
        catch (Exception ex)
        {
            rollbackErrors.Add(ex);
        }
    }

    private static void DeleteRollback(ReplacementState? state)
    {
        if (state?.RollbackPath is not null)
            StorageFiles.TryDeleteFile(state.RollbackPath);
    }

    private static SqliteConnection Database(string path, SqliteOpenMode mode, int timeout = 30)
        => new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = timeout
        }.ToString());

    private static async Task CopyDatabaseAsync(string sourcePath, string destinationPath, SqliteOpenMode mode, CancellationToken token)
    {
        await using var source = Database(sourcePath, SqliteOpenMode.ReadOnly, timeout: 5);
        await using var destination = Database(destinationPath, mode, timeout: 5);
        await source.OpenAsync(token);
        await destination.OpenAsync(token);
        token.ThrowIfCancellationRequested();
        source.BackupDatabase(destination);
    }

    private static async Task<long> ValidateHistoryDatabaseAsync(string databasePath, CancellationToken token)
    {
        await using var connection = Database(databasePath, SqliteOpenMode.ReadOnly);
        await connection.OpenAsync(token);
        var db = new HistoryDatabase(connection);
        token.ThrowIfCancellationRequested();
        var result = db.Scalar("PRAGMA quick_check")?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The history database integrity check failed: {result ?? "no result"}.");
        token.ThrowIfCancellationRequested();
        return Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM download_history"), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task CreateArchiveAsync(string path, string database, byte[] settings, CancellationToken token)
    {
        await using var output = StorageFiles.CreateNew(path);
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        BackupFileDescriptor history;
        await using (var source = StorageFiles.OpenRead(database))
        await using (var target = archive.CreateEntry(HistoryEntryName).Open())
            history = await CopyAndHashAsync(source, target, source.Length, token);

        await using (var target = archive.CreateEntry(SettingsEntryName).Open())
            await target.WriteAsync(settings, token);

        var manifest = new BackupManifest
        {
            FormatVersion = CurrentFormatVersion,
            Product = "EasyGet",
            CreatedUtc = _utcNow().ToUniversalTime(),
            History = history,
            Settings = new BackupFileDescriptor { Size = settings.Length, Sha256 = ComputeHash(settings) },
            ExplicitlyExcludedData = ExcludedDataCategories
        };
        await using var manifestStream = archive.CreateEntry(ManifestEntryName).Open();
        await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, token);
    }

    private static async Task<BackupFileDescriptor> CopyAndHashAsync(
        Stream input, Stream output, long size, CancellationToken token)
    {
        if (size is <= 0 or > MaxHistoryBytes)
            throw new InvalidDataException("The history database size is invalid.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            long written = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) > 0)
            {
                if (count > size - written)
                    throw new InvalidDataException("The history database exceeds its declared size.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                written += count;
            }
            if (written != size)
                throw new InvalidDataException("The history database was truncated.");
            return new BackupFileDescriptor { Size = written, Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task<byte[]> ReadEntryBytesAsync(ZipArchiveEntry entry, long maximum, CancellationToken token)
    {
        if (entry.Length <= 0 || entry.Length > maximum)
            throw new InvalidDataException($"Archive entry '{entry.FullName}' has an invalid size.");
        await using var input = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        await input.ReadExactlyAsync(bytes, token);
        if (input.ReadByte() != -1)
            throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds its declared size.");
        return bytes;
    }

    private static string ComputeHash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool FixedTimeHashEquals(string left, string right)
    {
        if (!IsSha256(left) || !IsSha256(right))
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static byte[] SerializeJsonObject(JsonObject value)
        => Encoding.UTF8.GetBytes(value.ToJsonString(JsonOptions) + Environment.NewLine);

    private static HashSet<string> BuildAllowedSettings()
    {
        var propertyNames = new[]
        {
            nameof(AppConfig.ConfigVersion),
            nameof(AppConfig.DefaultDownloadPath),
            nameof(AppConfig.CollectionDirectories),
            nameof(AppConfig.SelectedCollectionDirectory),
            nameof(AppConfig.DefaultFormat),
            nameof(AppConfig.DefaultQuality),
            nameof(AppConfig.DefaultSubtitle),
            nameof(AppConfig.ConcurrentFragments),
            nameof(AppConfig.MaxConcurrentDownloads),
            nameof(AppConfig.GlobalDownloadRateLimitKilobytesPerSecond),
            nameof(AppConfig.AutomaticCollectionRefreshEnabled),
            nameof(AppConfig.CollectionRefreshIntervalHours),
            nameof(AppConfig.UseAria2c),
            nameof(AppConfig.EnableDouyinSpecialEngine),
            nameof(AppConfig.DouyinMode),
            nameof(AppConfig.DouyinLimit),
            nameof(AppConfig.DouyinFilenameTemplate),
            nameof(AppConfig.DouyinFolderTemplate),
            nameof(AppConfig.DouyinAuthorDirectoryMode),
            nameof(AppConfig.DouyinGroupByMode),
            nameof(AppConfig.DouyinStartTime),
            nameof(AppConfig.DouyinEndTime),
            nameof(AppConfig.DouyinDownloadPinned),
            nameof(AppConfig.DouyinDownloadCover),
            nameof(AppConfig.DouyinDownloadAvatar),
            nameof(AppConfig.DouyinDownloadMusic),
            nameof(AppConfig.DouyinDownloadComments),
            nameof(AppConfig.DouyinCommentIncludeReplies),
            nameof(AppConfig.DouyinMaxComments),
            nameof(AppConfig.DouyinCommentPageSize),
            nameof(AppConfig.DouyinDownloadJson),
            nameof(AppConfig.DouyinEnableDatabase),
            nameof(AppConfig.DouyinIncrementalDownload),
            nameof(AppConfig.DouyinEnableBrowserFallback),
            nameof(AppConfig.DouyinLiveMaxDurationSeconds),
            nameof(AppConfig.DouyinLiveChunkSize),
            nameof(AppConfig.DouyinLiveIdleTimeoutSeconds),
            nameof(AppConfig.AutoCategorizeByPlatform),
            nameof(AppConfig.ClipboardMonitoringEnabled),
            nameof(AppConfig.PreventSleepDuringDownloads),
            nameof(AppConfig.MinimizeToTray),
            nameof(AppConfig.SystemNotificationsEnabled),
            nameof(AppConfig.AutomaticUpdateChecksEnabled),
            nameof(AppConfig.ThemeColor)
        };

        return propertyNames
            .Select(JsonNamingPolicy.CamelCase.ConvertName)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool ContainsSensitiveKey(string key)
    {
        var normalized = new string([.. key
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)]);
        return normalized.Contains("cookie", StringComparison.Ordinal)
               || normalized.Contains("session", StringComparison.Ordinal)
               || normalized.Contains("telegram", StringComparison.Ordinal)
               || normalized.StartsWith("tgapi", StringComparison.Ordinal)
               || normalized.StartsWith("tghash", StringComparison.Ordinal)
               || normalized.StartsWith("tgphone", StringComparison.Ordinal)
               || normalized.Contains("phonenumber", StringComparison.Ordinal)
               || normalized.Contains("proxyaddress", StringComparison.Ordinal);
    }

    private sealed class BackupManifest
    {
        public int FormatVersion { get; init; }
        public string Product { get; init; } = "";
        public DateTimeOffset CreatedUtc { get; init; }
        public BackupFileDescriptor History { get; init; } = new();
        public BackupFileDescriptor Settings { get; init; } = new();
        public IReadOnlyList<string> ExplicitlyExcludedData { get; init; } = [];
    }

    private sealed class BackupFileDescriptor
    {
        public long Size { get; init; }
        public string Sha256 { get; init; } = "";
    }

    private sealed record ReplacementState(
        string TargetPath,
        bool TargetExisted,
        string? RollbackPath);
}

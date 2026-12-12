using System.IO.Compression;
using System.Text;
using System.Text.Json;
using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public sealed class UserDataBackupServiceTests
{
    [Fact]
    public async Task CreateBackupAsync_ContainsOnlyValidatedHistoryAndSafeSettings()
    {
        using var root = new TestDirectory();
        var paths = CreatePaths(root, "source");
        Directory.CreateDirectory(Path.GetDirectoryName(paths.SettingsFilePath)!);
        await File.WriteAllTextAsync(paths.SettingsFilePath, """
            {
              "configVersion": 3,
              "defaultFormat": "mkv",
              "collectionDirectories": ["D:\\Collections\\RAG"],
              "selectedCollectionDirectory": "D:\\Collections\\RAG",
              "globalDownloadRateLimitKilobytesPerSecond": 2048,
              "automaticCollectionRefreshEnabled": false,
              "collectionRefreshIntervalHours": 72,
              "themeColor": "Rose",
              "cookieContent": "COOKIE-SECRET-123",
              "legacyCookiePlatform": "bilibili",
              "tgApiId": "123456",
              "tgApiHash": "TG-HASH-SECRET",
              "tgPhoneNumber": "+8613800000000",
              "proxyAddress": "http://user:password@example.test:8080"
            }
            """);
        Directory.CreateDirectory(root.Path("source", "sessions"));
        await File.WriteAllTextAsync(root.Path("source", "sessions", "telegram.session"), "SESSION-SECRET");

        using (var history = new HistoryService(paths.HistoryDatabasePath))
        {
            await history.AddAsync(new DownloadHistory
            {
                Url = "https://example.test/watch?v=content-1",
                Title = "First item",
                FilePath = root.Path("downloads", "first.mp4")
            });
        }

        var service = new UserDataBackupService(
            paths,
            () => new DateTimeOffset(2026, 7, 29, 1, 2, 3, TimeSpan.Zero));
        var archivePath = root.Path("exports", "easyget.zip");
        var preview = await service.CreateBackupAsync(archivePath);

        Assert.Equal(1, preview.HistoryRecordCount);
        Assert.Contains("defaultFormat", preview.IncludedSettingNames);
        Assert.Contains("collectionDirectories", preview.IncludedSettingNames);
        Assert.Contains("selectedCollectionDirectory", preview.IncludedSettingNames);
        Assert.Contains("globalDownloadRateLimitKilobytesPerSecond", preview.IncludedSettingNames);
        Assert.Contains("automaticCollectionRefreshEnabled", preview.IncludedSettingNames);
        Assert.Contains("collectionRefreshIntervalHours", preview.IncludedSettingNames);
        Assert.Contains("themeColor", preview.IncludedSettingNames);
        Assert.DoesNotContain("cookieContent", preview.IncludedSettingNames);
        Assert.DoesNotContain("tgApiHash", preview.IncludedSettingNames);
        Assert.NotEmpty(preview.ExplicitlyExcludedData);

        using var archive = ZipFile.OpenRead(archivePath);
        Assert.Equal(
            new[]
            {
                UserDataBackupService.HistoryEntryName,
                UserDataBackupService.ManifestEntryName,
                UserDataBackupService.SettingsEntryName
            },
            archive.Entries.Select(entry => entry.FullName).OrderBy(name => name).ToArray());
        var settingsText = await ReadEntryTextAsync(
            archive.GetEntry(UserDataBackupService.SettingsEntryName)!);
        Assert.Contains("\"defaultFormat\": \"mkv\"", settingsText, StringComparison.Ordinal);
        Assert.Contains("\"collectionDirectories\"", settingsText, StringComparison.Ordinal);
        Assert.Contains("\"selectedCollectionDirectory\"", settingsText, StringComparison.Ordinal);
        Assert.Contains("\"globalDownloadRateLimitKilobytesPerSecond\": 2048", settingsText, StringComparison.Ordinal);
        Assert.Contains("\"automaticCollectionRefreshEnabled\": false", settingsText, StringComparison.Ordinal);
        Assert.Contains("\"collectionRefreshIntervalHours\": 72", settingsText, StringComparison.Ordinal);
        Assert.DoesNotContain("COOKIE-SECRET-123", settingsText, StringComparison.Ordinal);
        Assert.DoesNotContain("cookieContent", settingsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TG-HASH-SECRET", settingsText, StringComparison.Ordinal);
        Assert.DoesNotContain("tgApi", settingsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proxyAddress", settingsText, StringComparison.OrdinalIgnoreCase);

        var validation = await service.ValidateBackupAsync(archivePath);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
    }

    [Fact]
    public async Task ValidateBackupAsync_RejectsUnexpectedEntries()
    {
        using var root = new TestDirectory();
        var paths = CreatePaths(root, "source");
        await SeedHistoryAsync(paths.HistoryDatabasePath, "https://example.test/item/1", "One");
        await WriteSettingsAsync(paths.SettingsFilePath, "Blue", "source-cookie", "source-hash");
        var service = new UserDataBackupService(paths);
        var archivePath = root.Path("backup.zip");
        await service.CreateBackupAsync(archivePath);

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            var unexpected = archive.CreateEntry("sessions/login.dat");
            await using var unexpectedStream = unexpected.Open();
            await unexpectedStream.WriteAsync(Encoding.UTF8.GetBytes("must-not-restore"));
        }

        var validation = await service.ValidateBackupAsync(archivePath);

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, error =>
            error.Contains("unexpected entry", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateBackupAsync_RejectsChecksumChanges()
    {
        using var root = new TestDirectory();
        var paths = CreatePaths(root, "source");
        await SeedHistoryAsync(paths.HistoryDatabasePath, "https://example.test/item/1", "One");
        await WriteSettingsAsync(paths.SettingsFilePath, "Blue", "source-cookie", "source-hash");
        var service = new UserDataBackupService(paths);
        var archivePath = root.Path("backup.zip");
        await service.CreateBackupAsync(archivePath);

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            archive.GetEntry(UserDataBackupService.SettingsEntryName)!.Delete();
            var replacement = archive.CreateEntry(UserDataBackupService.SettingsEntryName);
            await using var stream = replacement.Open();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"themeColor\":\"Amber\"}"));
        }

        var validation = await service.ValidateBackupAsync(archivePath);

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, error =>
            error.Contains("checksum", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RestoreBackupAsync_RestoresHistoryAndSafeSettingsWhilePreservingLocalSecrets()
    {
        using var root = new TestDirectory();
        var sourcePaths = CreatePaths(root, "source");
        await SeedHistoryAsync(
            sourcePaths.HistoryDatabasePath,
            "https://example.test/source",
            "Source history");
        await WriteSettingsAsync(sourcePaths.SettingsFilePath, "Rose", "source-cookie", "source-hash");
        var sourceService = new UserDataBackupService(sourcePaths);
        var archivePath = root.Path("transfer", "backup.zip");
        await sourceService.CreateBackupAsync(archivePath);

        var targetPaths = CreatePaths(root, "target");
        await SeedHistoryAsync(
            targetPaths.HistoryDatabasePath,
            "https://example.test/target",
            "Target history");
        await WriteSettingsAsync(targetPaths.SettingsFilePath, "Blue", "target-cookie", "target-hash");
        var targetService = new UserDataBackupService(
            targetPaths,
            () => new DateTimeOffset(2026, 7, 29, 2, 3, 4, TimeSpan.Zero));

        var restored = await targetService.RestoreBackupAsync(archivePath);

        Assert.NotNull(restored.SafetyBackupPath);
        Assert.True(File.Exists(restored.SafetyBackupPath));
        var safetyPreview = await targetService.PreviewBackupAsync(restored.SafetyBackupPath!);
        Assert.Equal(1, safetyPreview.HistoryRecordCount);

        using (var restoredHistory = new HistoryService(targetPaths.HistoryDatabasePath))
        {
            var item = Assert.Single(await restoredHistory.GetAllAsync());
            Assert.Equal("Source history", item.Title);
        }

        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(targetPaths.SettingsFilePath));
        Assert.Equal("Rose", settings.RootElement.GetProperty("themeColor").GetString());
        Assert.Equal("target-cookie", settings.RootElement.GetProperty("cookieContent").GetString());
        Assert.Equal("target-hash", settings.RootElement.GetProperty("tgApiHash").GetString());
        Assert.DoesNotContain(
            Directory.EnumerateFiles(root.Path("target"), "*", SearchOption.AllDirectories),
            path => Path.GetFileName(path).Contains(".restore-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestoreLegacySettings_SurvivesDesktopSaveAndRestartWithoutChangingLocalAccess()
    {
        using var root = new TestDirectory();
        var source = CreatePaths(root, "source");
        var target = CreatePaths(root, "target");
        await SeedHistoryAsync(source.HistoryDatabasePath, "https://example.test/old", "Restored history");
        await File.WriteAllTextAsync(source.SettingsFilePath, """
            {"configVersion":3,"themeColor":"Rose","defaultFormat":"mkv","defaultQuality":"720",
             "maxConcurrentDownloads":4,"smartCookieEnabled":true,"agentUseLocalSessions":true,
             "tgApiHash":"foreign","proxyAddress":"http://foreign.test"}
            """);
        var zip = root.Path("restore.zip");
        await new UserDataBackupService(source).CreateBackupAsync(zip);

        var config = new ConfigService(root.Path("target"));
        var local = config.Config;
        local.DefaultDownloadPath = root.Path("downloads");
        local.SmartCookieEnabled = local.AgentUseLocalSessions = false;
        local.TgApiHash = "local";
        local.ProxyAddress = "http://localhost:9000";
        local.ThemeColor = "Blue";
        Assert.True(await config.SaveAsync());
        Assert.True(await config.SaveAsync()); // A newer config.backup.json exists.
        using var history = new HistoryService(target.HistoryDatabasePath);
        var environment = new EnvironmentService(config);
        using var manager = new DownloadManager(new YtDlpService(config, environment), history, config);
        using var telegram = new TelegramDownloadService(config);
        var vm = new EasyGet.ViewModels.SettingsViewModel(config, environment, manager, telegram,
            userDataBackupService: new UserDataBackupService(target));

        await vm.RestoreBackupFileAsync(zip);
        Assert.Same(local, config.Config);
        Assert.Equal("Restored history", Assert.Single(await history.GetAllAsync()).Title);
        Assert.Equal("Rose", vm.SelectedThemeColor);
        Assert.Equal("720p", vm.DefaultQuality);
        Assert.Equal("mkv", vm.DefaultFormat);
        Assert.False(vm.AgentUseLocalSessions);
        Assert.False(vm.SmartCookieEnabled);
        Assert.Equal("local", vm.TgApiHash);
        Assert.Equal("http://localhost:9000", vm.ProxyAddress);
        using (var disk = JsonDocument.Parse(await File.ReadAllTextAsync(target.SettingsFilePath)))
            Assert.Equal(AppConfig.CurrentConfigVersion, disk.RootElement.GetProperty("configVersion").GetInt32());

        // Match the application's shutdown sequence, including a subsequent view-model edit.
        vm.MinimizeToTray = !vm.MinimizeToTray;
        Assert.True(await vm.FlushPendingSaveAsync());
        Assert.True(await config.SaveAsync());
        var reopened = new ConfigService(root.Path("target"));
        await reopened.LoadAsync();
        Assert.Equal("Rose", reopened.Config.ThemeColor);
        Assert.Equal("mkv", reopened.Config.DefaultFormat);
        Assert.Equal("720", reopened.Config.DefaultQuality);
        Assert.False(reopened.Config.AgentUseLocalSessions);
        Assert.False(reopened.Config.SmartCookieEnabled);
        Assert.Equal("local", reopened.Config.TgApiHash);
        Assert.Equal("http://localhost:9000", reopened.Config.ProxyAddress);
    }

    [Fact]
    public async Task RestoreMissingPrimary_PreservesFallbackSettingsWithoutEnablingAgentSessions()
    {
        using var root = new TestDirectory();
        var source = CreatePaths(root, "source");
        var target = CreatePaths(root, "target");
        await SeedHistoryAsync(source.HistoryDatabasePath, "https://example.test/from", "Imported");
        await WriteSettingsAsync(source.SettingsFilePath, "Rose", "foreign", "foreign");
        var archive = root.Path("transfer.zip");
        await new UserDataBackupService(source).CreateBackupAsync(archive);
        Directory.CreateDirectory(root.Path("target"));
        await File.WriteAllTextAsync(root.Path("target", "config.backup.json"), """
            {"configVersion":5,"agentUseLocalSessions":true,"smartCookieEnabled":false,"tgApiHash":"local"}
            """);
        await new UserDataBackupService(target).RestoreBackupAsync(archive);
        using var settings = JsonDocument.Parse(await File.ReadAllBytesAsync(target.SettingsFilePath));
        Assert.Equal("local", settings.RootElement.GetProperty("tgApiHash").GetString());
        Assert.False(settings.RootElement.GetProperty("agentUseLocalSessions").GetBoolean());
        Assert.False(settings.RootElement.GetProperty("smartCookieEnabled").GetBoolean());
        Assert.Equal("Rose", settings.RootElement.GetProperty("themeColor").GetString());
    }

    [Fact]
    public async Task RestoreBusyDatabase_RollsBackSettingsAndRetainsLocalHistory()
    {
        using var root = new TestDirectory();
        var source = CreatePaths(root, "source");
        var target = CreatePaths(root, "target");
        await SeedHistoryAsync(source.HistoryDatabasePath, "https://example.test/from", "Imported");
        await WriteSettingsAsync(source.SettingsFilePath, "Rose", "foreign", "foreign");
        await SeedHistoryAsync(target.HistoryDatabasePath, "https://example.test/to", "Local");
        var config = new ConfigService(root.Path("target"));
        config.Config.ThemeColor = "Blue";
        config.Config.DefaultDownloadPath = root.Path("downloads");
        config.Config.TgApiHash = "local";
        config.Config.AgentUseLocalSessions = false;
        Assert.True(await config.SaveAsync());
        var original = await File.ReadAllBytesAsync(target.SettingsFilePath);
        var zip = root.Path("restore.zip");
        await new UserDataBackupService(source).CreateBackupAsync(zip);

        using (var writer = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = target.HistoryDatabasePath, Pooling = false
            }.ToString()))
        {
            writer.Open();
            using var activeWrite = writer.BeginTransaction(deferred: false);
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
                new UserDataBackupService(target).RestoreWithConfigAsync(zip, config));
        }

        Assert.Equal(original, await File.ReadAllBytesAsync(target.SettingsFilePath));
        Assert.Equal("Blue", config.Config.ThemeColor);
        Assert.False(config.Config.AgentUseLocalSessions);
        Assert.Equal("local", config.Config.TgApiHash);
        Assert.Single(Directory.EnumerateFiles(target.SafetyBackupDirectory, "*.zip"));
        Assert.Empty(Directory.EnumerateFiles(root.Path("target"), "*.restore-*"));
        using var history = new HistoryService(target.HistoryDatabasePath);
        Assert.Equal("Local", Assert.Single(await history.GetAllAsync()).Title);
    }

    [Fact]
    public async Task RestoreBackupAsync_UsesValidatedDatabaseAndSettingsIfSourceArchiveIsReplaced()
    {
        using var root = new TestDirectory();
        var source = CreatePaths(root, "source");
        var target = CreatePaths(root, "target");
        await SeedHistoryAsync(source.HistoryDatabasePath, "https://example.test/one", "Validated row");
        await SeedHistoryAsync(target.HistoryDatabasePath, "https://example.test/two", "Local row");
        await WriteSettingsAsync(source.SettingsFilePath, "Rose", "source-cookie", "source-hash");
        await WriteSettingsAsync(target.SettingsFilePath, "Blue", "local-cookie", "local-hash");
        var path = root.Path("original.zip");
        await new UserDataBackupService(source).CreateBackupAsync(path);
        var replaced = false;
        var service = new UserDataBackupService(target, () =>
        {
            // The safety backup timestamp is requested between validation and replacement.
            File.WriteAllText(path, "the selected archive was changed");
            replaced = true;
            return DateTimeOffset.UnixEpoch;
        });

        var restored = await service.RestoreBackupAsync(path);
        Assert.True(replaced);
        Assert.True(File.Exists(restored.SafetyBackupPath));
        using var history = new HistoryService(target.HistoryDatabasePath);
        Assert.Equal("Validated row", Assert.Single(await history.GetAllAsync()).Title);
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(target.SettingsFilePath));
        Assert.Equal("Rose", settings.RootElement.GetProperty("themeColor").GetString());
        Assert.Equal("local-cookie", settings.RootElement.GetProperty("cookieContent").GetString());
    }

    [Fact]
    public async Task RestoreBackupAsync_RoundTripsCollectionSubscriptionItemsAndBatchMetadata()
    {
        using var root = new TestDirectory();
        var sourcePaths = CreatePaths(root, "collection-source");
        await WriteSettingsAsync(sourcePaths.SettingsFilePath, "Rose", "source-cookie", "source-hash");
        using (var history = new HistoryService(sourcePaths.HistoryDatabasePath))
        {
            var subscription = await history.UpsertCollectionSubscriptionAsync(
                new CollectionSubscription
                {
                    CanonicalKey = "extractor:bilibili:season-42",
                    SourceUrl = "https://example.test/collection/42",
                    Platform = "Bilibili",
                    Title = "Tracked collection",
                    OutputDirectory = root.Path("downloads", "collection-42"),
                    Format = "mkv",
                    Quality = "1080",
                    Subtitle = "all",
                    BatchId = "batch-from-backup",
                    BatchName = "Tracked collection batch",
                    AutoCheckEnabled = true,
                    CheckInterval = TimeSpan.FromHours(12)
                },
                [new CollectionSubscriptionItemSnapshot
                {
                    EntryKey = "extractor:bilibili:BV1-old",
                    EntryId = "BV1-old",
                    Url = "https://example.test/video/old",
                    Title = "Old video",
                    Position = 1
                }],
                new DateTimeOffset(2026, 8, 30, 1, 0, 0, TimeSpan.Zero));
            await history.ApplyCollectionSubscriptionSnapshotAsync(
                subscription.Id,
                [
                    new CollectionSubscriptionItemSnapshot
                    {
                        EntryKey = "extractor:bilibili:BV1-old",
                        EntryId = "BV1-old",
                        Url = "https://example.test/video/old",
                        Title = "Old video",
                        Position = 1
                    },
                    new CollectionSubscriptionItemSnapshot
                    {
                        EntryKey = "extractor:bilibili:BV1-new",
                        EntryId = "BV1-new",
                        Url = "https://example.test/video/new",
                        Title = "New video",
                        Position = 2
                    }
                ],
                attemptedAtUtc: new DateTimeOffset(2026, 8, 30, 13, 0, 0, TimeSpan.Zero));
            await history.UpdateCollectionSubscriptionItemStatesAsync(
                subscription.Id,
                [new CollectionSubscriptionItemStateUpdate
                {
                    EntryKey = "extractor:bilibili:BV1-new",
                    State = CollectionSubscriptionItemState.Failed,
                    TaskId = "failed-task-42"
                }]);
        }

        var archivePath = root.Path("transfer", "collection-backup.zip");
        await new UserDataBackupService(sourcePaths).CreateBackupAsync(archivePath);

        var targetPaths = CreatePaths(root, "collection-target");
        await SeedHistoryAsync(
            targetPaths.HistoryDatabasePath,
            "https://example.test/target",
            "Target history");
        await WriteSettingsAsync(targetPaths.SettingsFilePath, "Blue", "target-cookie", "target-hash");
        await new UserDataBackupService(targetPaths).RestoreBackupAsync(archivePath);

        using var restoredHistory = new HistoryService(targetPaths.HistoryDatabasePath);
        var restored = Assert.Single(await restoredHistory.GetCollectionSubscriptionsAsync());
        Assert.Equal("batch-from-backup", restored.BatchId);
        Assert.Equal("Tracked collection batch", restored.BatchName);
        Assert.Equal("mkv", restored.Format);
        Assert.Equal(TimeSpan.FromHours(12), restored.CheckInterval);
        Assert.Equal(2, restored.Items.Count);
        var failed = restored.Items.Single(item => item.EntryKey == "extractor:bilibili:BV1-new");
        Assert.Equal(CollectionSubscriptionItemState.Failed, failed.State);
        Assert.Equal("failed-task-42", failed.TaskId);
        Assert.True(failed.IsPresent);
    }

    [Fact]
    public async Task RestoreBackupAsync_DoesNotOverwriteWhenArchiveValidationFails()
    {
        using var root = new TestDirectory();
        var sourcePaths = CreatePaths(root, "source");
        await SeedHistoryAsync(sourcePaths.HistoryDatabasePath, "https://example.test/source", "Source");
        await WriteSettingsAsync(sourcePaths.SettingsFilePath, "Rose", "source-cookie", "source-hash");
        var archivePath = root.Path("invalid.zip");
        await new UserDataBackupService(sourcePaths).CreateBackupAsync(archivePath);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("cookies.txt");
            await using var stream = entry.Open();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("secret"));
        }

        var targetPaths = CreatePaths(root, "target");
        await SeedHistoryAsync(targetPaths.HistoryDatabasePath, "https://example.test/target", "Keep me");
        await WriteSettingsAsync(targetPaths.SettingsFilePath, "Blue", "target-cookie", "target-hash");
        var targetService = new UserDataBackupService(targetPaths);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            targetService.RestoreBackupAsync(archivePath));

        using var history = new HistoryService(targetPaths.HistoryDatabasePath);
        Assert.Equal("Keep me", Assert.Single(await history.GetAllAsync()).Title);
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(targetPaths.SettingsFilePath));
        Assert.Equal("Blue", settings.RootElement.GetProperty("themeColor").GetString());
        Assert.Equal("target-cookie", settings.RootElement.GetProperty("cookieContent").GetString());
        var safetyBackups = Directory.Exists(targetPaths.SafetyBackupDirectory)
            ? Directory.EnumerateFiles(targetPaths.SafetyBackupDirectory)
            : Enumerable.Empty<string>();
        Assert.Empty(safetyBackups);
    }

    private static UserDataBackupPaths CreatePaths(TestDirectory root, string name)
    {
        var configRoot = root.Path(name);
        return new UserDataBackupPaths(
            Path.Combine(configRoot, "history.db"),
            Path.Combine(configRoot, "config.json"),
            Path.Combine(configRoot, "backups"),
            root.Path("work", name));
    }

    private static async Task SeedHistoryAsync(string path, string url, string title)
    {
        using var history = new HistoryService(path);
        await history.AddAsync(new DownloadHistory
        {
            Url = url,
            Title = title,
            FilePath = Path.ChangeExtension(path, ".mp4")
        });
    }

    private static async Task WriteSettingsAsync(
        string path,
        string theme,
        string cookie,
        string telegramHash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $$"""
            {
              "configVersion": 3,
              "defaultFormat": "mp4",
              "themeColor": "{{theme}}",
              "cookieContent": "{{cookie}}",
              "tgApiId": "42",
              "tgApiHash": "{{telegramHash}}",
              "tgPhoneNumber": "+8613800000000"
            }
            """);
    }

    private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry)
    {
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}

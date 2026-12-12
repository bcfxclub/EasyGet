using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.HistorySqlite;

namespace EasyGet.Services;

/// <summary>
/// SQLite 下载历史记录管理服务
/// </summary>
public partial class HistoryService : IDisposable, IQueueHistory, IHistoryReader, ISubscriptionScheduleReader
{
    private const string HistoryColumns = "id, url, title, platform, format, quality, file_size, file_path, attachment_file_paths, download_time, thumbnail_url, batch_id, batch_name, batch_directory, folder_id";
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly string _dbPath;
    private SqliteConnection _connection;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private int _disposed;

    public event Action<DownloadHistory>? HistoryAdded;
    public event Action? HistoryInvalidated;

    public HistoryService()
        : this(GetDefaultDatabasePath())
    {
    }

    internal HistoryService(string dbPath)
    {
        var dbDir = Path.GetDirectoryName(dbPath)
            ?? throw new ArgumentException("Database path must include a directory.", nameof(dbPath));
        Directory.CreateDirectory(dbDir);
        _dbPath = dbPath;
        _connection = CreateConnection(_dbPath);
        try
        {
            OpenAndInitialize();
        }
        catch (SqliteException ex) when (IsCorruptDatabaseError(ex))
        {
            TryDisposeConnection(_connection);
            QuarantineCorruptDatabase(_dbPath);
            _connection = CreateConnection(_dbPath);
            try
            {
                OpenAndInitialize();
            }
            catch
            {
                TryDisposeConnection(_connection);
                throw;
            }
        }
        catch
        {
            TryDisposeConnection(_connection);
            throw;
        }
    }

    private static bool IsCorruptDatabaseError(SqliteException exception)
        => exception.SqliteErrorCode is 11 or 26; // SQLITE_CORRUPT or SQLITE_NOTADB

    private static string GetDefaultDatabasePath()
    {
        var dbDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyGet");
        return Path.Combine(dbDir, "history.db");
    }

    private static SqliteConnection CreateConnection(string dbPath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false
        }.ToString();
        return new SqliteConnection(connectionString);
    }

    private void OpenAndInitialize()
    {
        _connection.Open();
        InitializeDatabase();
    }

    private static void QuarantineCorruptDatabase(string dbPath)
    {
        var directory = Path.GetDirectoryName(dbPath)
            ?? throw new InvalidOperationException("Database path must include a directory.");
        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var corruptPath = Path.Combine(directory, $"history.corrupt-{timestamp}.db");
        for (var suffix = 1; File.Exists(corruptPath); suffix++)
            corruptPath = Path.Combine(directory, $"history.corrupt-{timestamp}-{suffix}.db");

        MoveIfExists(dbPath, corruptPath);
        MoveIfExists(dbPath + "-wal", corruptPath + "-wal");
        MoveIfExists(dbPath + "-shm", corruptPath + "-shm");
    }

    private static void MoveIfExists(string source, string destination)
    {
        if (File.Exists(source))
            File.Move(source, destination);
    }

    private static void TryDisposeConnection(SqliteConnection connection)
    {
        try
        {
            connection.Dispose();
        }
        catch
        {
            // Closing a failed connection must not hide the original database error.
        }
    }

    private void InitializeDatabase()
    {
        var db = new HistoryDatabase(_connection);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS download_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                url TEXT NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                platform TEXT NOT NULL DEFAULT '',
                format TEXT NOT NULL DEFAULT '',
                quality TEXT NOT NULL DEFAULT '',
                file_size INTEGER NOT NULL DEFAULT 0,
                file_path TEXT NOT NULL DEFAULT '',
                attachment_file_paths TEXT NOT NULL DEFAULT '[]',
                download_time TEXT NOT NULL DEFAULT (datetime('now', 'localtime')),
                thumbnail_url TEXT NOT NULL DEFAULT '',
                batch_id TEXT NOT NULL DEFAULT '',
                batch_name TEXT NOT NULL DEFAULT '',
                batch_directory TEXT NOT NULL DEFAULT '',
                folder_id INTEGER NOT NULL DEFAULT 0
            )
            """);

        EnsureTableColumns(_connection, "download_history", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["thumbnail_url"] = "TEXT NOT NULL DEFAULT ''",
            ["batch_id"] = "TEXT NOT NULL DEFAULT ''",
            ["batch_name"] = "TEXT NOT NULL DEFAULT ''",
            ["batch_directory"] = "TEXT NOT NULL DEFAULT ''",
            ["folder_id"] = "INTEGER NOT NULL DEFAULT 0",
            ["attachment_file_paths"] = "TEXT NOT NULL DEFAULT '[]'"
        });

        db.Execute("""
            CREATE INDEX IF NOT EXISTS idx_download_history_download_time_desc
                ON download_history (download_time DESC);
            CREATE INDEX IF NOT EXISTS idx_download_history_batch_id ON download_history (batch_id);
            CREATE TABLE IF NOT EXISTS history_folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL COLLATE NOCASE,
                created_at TEXT NOT NULL DEFAULT (datetime('now', 'localtime'))
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_history_folders_name ON history_folders (name COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS idx_download_history_folder_id ON download_history (folder_id);
            """);
        new CollectionSubscriptionSchema(_connection).Initialize();
    }

    /// <summary>
    /// 添加下载记录
    /// </summary>
    public async Task AddAsync(DownloadHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);

        var result = await WithConnectionAsync(db => db.Scalar("""
            INSERT INTO download_history (
                url, title, platform, format, quality, file_size, file_path, attachment_file_paths,
                download_time, thumbnail_url, batch_id, batch_name, batch_directory, folder_id)
            VALUES ($url, $title, $platform, $format, $quality, $size, $file, $attachments,
                $time, $thumbnail, $batchId, $batchName, $directory, $folder)
            RETURNING id
            """,
            ("$url", history.Url ?? ""), ("$title", history.Title ?? ""), ("$platform", history.Platform ?? ""),
            ("$format", history.Format ?? ""), ("$quality", history.Quality ?? ""), ("$size", history.FileSize),
            ("$file", history.FilePath ?? ""), ("$attachments", SerializeAttachmentFilePaths(history.AttachmentFilePaths)),
            ("$time", FormatTime(history.DownloadTime)), ("$thumbnail", history.ThumbnailUrl ?? ""),
            ("$batchId", history.BatchId ?? ""), ("$batchName", history.BatchName ?? ""),
            ("$directory", history.BatchDirectory ?? ""), ("$folder", Math.Max(0, history.FolderId))));
        history.Id = result is long id && id > 0
            ? id : throw new InvalidOperationException("SQLite did not return a valid history row id.");
        EventDelivery.Raise(HistoryAdded, history);
    }

    /// <summary>
    /// 获取所有下载记录（按时间倒序）
    /// </summary>
    public Task<List<DownloadHistory>> GetAllAsync(string? searchKeyword = null)
        => WithConnectionAsync(db =>
        {
            const string query = $"SELECT {HistoryColumns} FROM download_history";
            const string order = " ORDER BY download_time DESC, id DESC";
            const string filter = " WHERE title LIKE $key OR url LIKE $key OR platform LIKE $key OR batch_name LIKE $key";
            return string.IsNullOrWhiteSpace(searchKeyword)
                ? db.Query(query + order, ReadHistory)
                : db.Query(query + filter + order, ReadHistory, ("$key", $"%{searchKeyword}%"));
        });

    // The SELECT list is fixed by HistoryColumns even for migrated databases.
    private static DownloadHistory ReadHistory(SqliteDataReader reader) => new()
    {
        Id = ReadNonNegativeInt64(reader, 0),
        Url = ReadString(reader, 1),
        Title = ReadString(reader, 2),
        Platform = ReadString(reader, 3),
        Format = ReadString(reader, 4),
        Quality = ReadString(reader, 5),
        FileSize = ReadNonNegativeInt64(reader, 6),
        FilePath = ReadString(reader, 7),
        AttachmentFilePaths = DeserializeAttachmentFilePaths(ReadString(reader, 8)),
        DownloadTime = ParseDownloadTime(ReadString(reader, 9)),
        ThumbnailUrl = ReadString(reader, 10),
        BatchId = ReadString(reader, 11),
        BatchName = ReadString(reader, 12),
        BatchDirectory = ReadString(reader, 13),
        FolderId = ReadNonNegativeInt64(reader, 14)
    };

    /// <summary>
    /// Reads only the paths needed by the move-target picker, without materializing
    /// every history record or decoding its attachment JSON.
    /// </summary>
    internal Task<IReadOnlyList<string>> GetKnownDirectoriesAsync()
        => WithConnectionAsync<IReadOnlyList<string>>(db =>
        {
            using var cmd = db.Command("SELECT batch_directory, file_path FROM download_history");
            var directories = new HashSet<string>(PathComparer);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var batchDirectory = ReadString(reader, 0);
                var directory = string.IsNullOrWhiteSpace(batchDirectory)
                    ? BatchDownloadOrganizer.ResolveOutputDirectory(ReadString(reader, 1))
                    : batchDirectory;
                if (!string.IsNullOrWhiteSpace(directory))
                    directories.Add(directory);
            }

            return directories.ToList();
        });

    /// <summary>
    /// Gets previously used collection directories, ordered by their latest download.
    /// </summary>
    public Task<List<ExistingCollectionFolder>> GetExistingCollectionFoldersAsync()
        => WithConnectionAsync(db =>
        {
            var folders = db.Query("""
                WITH ranked AS (
                    SELECT batch_id, batch_directory, batch_name, download_time,
                           ROW_NUMBER() OVER (
                               PARTITION BY batch_id, batch_directory
                               ORDER BY TRIM(COALESCE(batch_name, '')) <> '' DESC, download_time DESC, id DESC
                           ) AS name_rank
                    FROM download_history
                    WHERE TRIM(COALESCE(batch_id, '')) <> '' AND TRIM(COALESCE(batch_directory, '')) <> ''
                )
                SELECT batch_id, batch_directory, COUNT(*), MAX(download_time),
                       MAX(batch_name) FILTER (WHERE name_rank = 1 AND TRIM(batch_name) <> '')
                FROM ranked GROUP BY batch_id, batch_directory
                """, row => new ExistingCollectionFolder
            {
                BatchId = ReadString(row, 0),
                Directory = ReadString(row, 1),
                ExistingItemCount = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(row, 2)),
                LastDownloadTime = ParseDownloadTime(ReadString(row, 3)),
                Name = ReadString(row, 4)
            });
            folders.AddRange(ReadLegacyCollectionFolders(db));
            return folders
                .OrderByDescending(folder => folder.LastDownloadTime)
                .ThenBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(folder => folder.Directory, PathComparer)
                .ToList();
        });

    private static IEnumerable<ExistingCollectionFolder> ReadLegacyCollectionFolders(HistoryDatabase db)
    {
        using var cmd = db.Command("""
            SELECT url, title, file_path, download_time
            FROM download_history
            WHERE TRIM(COALESCE(batch_id, '')) = '' AND TRIM(COALESCE(batch_directory, '')) = ''
            ORDER BY download_time DESC, id DESC
            """);

        // Keep only the latest metadata and first meaningful title per directory.
        var groups = new Dictionary<string, Dictionary<string, LegacyFolder>>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var url = ReadString(reader, 0);
            if (!BatchDownloadOrganizer.TryDescribeCollectionUrl(url, out var key, out var displayName))
                continue;
            var directory = BatchDownloadOrganizer.ResolveOutputDirectory(ReadString(reader, 2));
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            if (!groups.TryGetValue(key, out var directories))
                groups.Add(key, directories = new(PathComparer));
            if (!directories.TryGetValue(directory, out var folder))
                directories.Add(directory, folder = new());
            folder.Count++;
            var time = ParseDownloadTime(ReadString(reader, 3));
            if (folder.Count == 1 || time > folder.Latest)
                (folder.Latest, folder.Url, folder.Name, folder.Directory) = (time, url, displayName, directory);
            if (string.IsNullOrWhiteSpace(folder.Title)
                && CollectionNamingService.TryExtractCollectionTitle(ReadString(reader, 1), out var title))
                folder.Title = title;
        }

        foreach (var directories in groups.Values)
        {
            if (directories.Count == 1 && directories.Values.First().Count == 1)
                continue;
            foreach (var folder in directories.Values)
            {
                var name = string.IsNullOrWhiteSpace(folder.Title) ? folder.Name : folder.Title;
                yield return new ExistingCollectionFolder
                {
                    BatchId = BatchDownloadOrganizer.CreateBatchId(folder.Url, name),
                    Name = name,
                    Directory = folder.Directory,
                    ExistingItemCount = folder.Count,
                    LastDownloadTime = folder.Latest
                };
            }
        }
    }

    private sealed class LegacyFolder
    {
        public int Count;
        public DateTime Latest;
        public string Url = "", Name = "", Directory = "", Title = "";
    }

    private static string FormatTime(DateTime time)
        => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime ParseDownloadTime(string value) => DateTime.TryParseExact(
            value,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? parsed
            : DateTime.MinValue;

    private static string SerializeAttachmentFilePaths(IEnumerable<string>? attachmentFilePaths)
        => JsonSerializer.Serialize(NormalizeAttachmentFilePaths(attachmentFilePaths));

    private static List<string> DeserializeAttachmentFilePaths(string? value)
    {
        if (value == "[]" || string.IsNullOrWhiteSpace(value))
            return [];

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(value);
            return NormalizeAttachmentFilePaths(parsed);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> NormalizeAttachmentFilePaths(IEnumerable<string>? paths)
        => paths?.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path.Trim())
            .Distinct(StringComparer.Ordinal).ToList() ?? [];

    /// <summary>
    /// 清空所有历史记录
    /// </summary>
    public Task ClearAllAsync() => ChangeHistoryAsync("DELETE FROM download_history");

    /// <summary>
    /// 删除单条记录
    /// </summary>
    public Task DeleteAsync(long id)
        => ChangeHistoryAsync("DELETE FROM download_history WHERE id = $id", ("$id", id));

    public Task<int> GetCountAsync() => CountAsync("SELECT COUNT(*) FROM download_history");

    public Task<int> GetUnfiledCountAsync()
        => CountAsync("SELECT COUNT(*) FROM download_history WHERE folder_id = 0");

    private Task<int> CountAsync(string sql)
        => WithConnectionAsync(db => db.Scalar(sql) is long count ? (int)Math.Clamp(count, 0, int.MaxValue) : 0);

    public Task<List<HistoryFolder>> GetFoldersAsync()
        => WithConnectionAsync(db => db.Query("""
            SELECT f.id, f.name, f.created_at, COUNT(h.id)
            FROM history_folders f LEFT JOIN download_history h ON h.folder_id = f.id
            GROUP BY f.id, f.name, f.created_at
            ORDER BY f.created_at ASC, f.id ASC
            """, row => new HistoryFolder
        {
            Id = ReadNonNegativeInt64(row, 0),
            Name = ReadString(row, 1),
            CreatedAt = ParseDownloadTime(ReadString(row, 2)),
            ItemCount = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(row, 3))
        }));

    public async Task<HistoryFolder> CreateFolderAsync(string name)
    {
        var normalizedName = NormalizeFolderName(name);
        var createdAt = DateTime.Now;
        var result = await WithConnectionAsync(db => db.Scalar(
            "INSERT INTO history_folders (name, created_at) VALUES ($name, $time) RETURNING id",
            ("$name", normalizedName), ("$time", FormatTime(createdAt))));
        return new HistoryFolder { Id = Convert.ToInt64(result, CultureInfo.InvariantCulture), Name = normalizedName, CreatedAt = createdAt };
    }

    public async Task RenameFolderAsync(long folderId, string name)
    {
        if (folderId <= 0)
            return;
        var normalizedName = NormalizeFolderName(name);
        await WithConnectionAsync(db => db.Execute("UPDATE history_folders SET name = $name WHERE id = $id",
            ("$name", normalizedName), ("$id", folderId)));
    }

    public async Task DeleteFolderAsync(long folderId)
    {
        if (folderId <= 0)
            return;
        await WithConnectionAsync(db => db.InTransaction(tx =>
        {
            tx.Execute("UPDATE download_history SET folder_id = 0 WHERE folder_id = $id", ("$id", folderId));
            return tx.Execute("DELETE FROM history_folders WHERE id = $id", ("$id", folderId));
        }));
    }

    // Bind the entire selection at once without hitting SQLite's SQL variable limit.
    private const string SelectedIds = " WHERE id IN (SELECT value FROM json_each($ids))";

    public async Task MoveToFolderAsync(IEnumerable<long> historyIds, long folderId)
    {
        var ids = NormalizeHistoryIds(historyIds);
        if (ids.Count == 0 || folderId < 0)
            return;
        await WithConnectionAsync(db => db.InTransaction(tx =>
        {
            if (folderId > 0 && tx.Scalar("SELECT 1 FROM history_folders WHERE id = $id", ("$id", folderId)) is null)
                throw new InvalidOperationException("目标整理文件夹不存在。");
            return tx.Execute("UPDATE download_history SET folder_id = $folder" + SelectedIds,
                ("$folder", folderId), ("$ids", JsonSerializer.Serialize(ids)));
        }));
    }

    public async Task MoveToDirectoryGroupAsync(
        IEnumerable<long> historyIds,
        string batchId,
        string batchName,
        string directory)
    {
        var ids = NormalizeHistoryIds(historyIds);
        if (ids.Count == 0)
            return;
        if (string.IsNullOrWhiteSpace(batchId))
            throw new ArgumentException("目标文件夹标识不能为空。", nameof(batchId));
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("目标文件夹路径不能为空。", nameof(directory));

        var fullDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(directory.Trim()));
        if (!Directory.Exists(fullDirectory))
            throw new DirectoryNotFoundException($"目标文件夹不存在：{fullDirectory}");

        var normalizedName = string.IsNullOrWhiteSpace(batchName)
            ? Path.GetFileName(fullDirectory)
            : batchName.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName))
            normalizedName = "本地文件夹";

        await ChangeHistoryAsync("""
            UPDATE download_history SET folder_id = 0, batch_id = $batchId,
                batch_name = $batchName, batch_directory = $directory
            """ + SelectedIds, ("$batchId", batchId.Trim()), ("$batchName", normalizedName),
            ("$directory", fullDirectory), ("$ids", JsonSerializer.Serialize(ids)));
    }

    public async Task DeleteManyAsync(IEnumerable<long> historyIds)
    {
        var ids = NormalizeHistoryIds(historyIds);
        if (ids.Count > 0)
            await ChangeHistoryAsync("DELETE FROM download_history" + SelectedIds, ("$ids", JsonSerializer.Serialize(ids)));
    }

    private static List<long> NormalizeHistoryIds(IEnumerable<long> historyIds)
        => [.. historyIds
            .Where(id => id > 0)
            .Distinct()];

    private static string NormalizeFolderName(string? value)
    {
        var name = (value ?? "").Trim();
        if (name.Length == 0)
            throw new ArgumentException("文件夹名称不能为空。", nameof(value));
        if (name.Length > 40)
            throw new ArgumentException("文件夹名称不能超过 40 个字符。", nameof(value));
        return name;
    }

    /// <summary>删除同一批量/合集任务的全部历史记录</summary>
    public Task DeleteBatchAsync(string batchId)
        => string.IsNullOrWhiteSpace(batchId) ? Task.CompletedTask
            : ChangeHistoryAsync("DELETE FROM download_history WHERE batch_id = $batch", ("$batch", batchId.Trim()));

    private async Task ChangeHistoryAsync(string sql, params (string Name, object? Value)[] bindings)
    {
        if (await WithConnectionAsync(db => db.Execute(sql, bindings)) > 0)
            EventDelivery.Raise(HistoryInvalidated);
    }

    // Microsoft.Data.Sqlite executes database operations synchronously. Only acquiring the
    // queue gate is asynchronous. Release it before invoking observers that can re-enter.
    private async Task<T> WithConnectionAsync<T>(Func<HistoryDatabase, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _connectionGate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return operation(new HistoryDatabase(_connection));
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        HistoryAdded = null;
        HistoryInvalidated = null;
        // Do not block the UI thread while an asynchronous SQLite operation owns the gate.
        _ = DisposeConnectionWhenIdleAsync();
        GC.SuppressFinalize(this);
    }

    private async Task DisposeConnectionWhenIdleAsync()
    {
        await _connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _connection.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[HistoryService] Failed to dispose the database connection: {ex.Message}");
        }
        finally
        {
            _connectionGate.Release();
        }
    }
}

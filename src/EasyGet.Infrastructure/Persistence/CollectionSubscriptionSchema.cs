using Microsoft.Data.Sqlite;
using static EasyGet.Services.CollectionSubscriptionSql;
using static EasyGet.Services.HistorySqlite;

namespace EasyGet.Services;

/// <summary>Installs and repairs the subscription schema in one startup transaction.</summary>
internal sealed class CollectionSubscriptionSchema(SqliteConnection connection)
{
    public void Initialize()
    {
        using var transaction = connection.BeginTransaction();
        var db = new HistoryDatabase(connection, transaction);
        EnsureTables(db);
        if (RequiresCollectionKeyMigration(db))
        {
            db.Execute("""
                DROP INDEX IF EXISTS idx_collection_subscriptions_canonical_key;
                DROP INDEX IF EXISTS idx_collection_subscription_items_key;
                """);
            NormalizeLegacyCollectionKeys(db);
            MergeDuplicateCollectionSubscriptions(db);
            MergeDuplicateCollectionItems(db);
            db.Execute("""
                CREATE UNIQUE INDEX idx_collection_subscriptions_canonical_key
                    ON collection_subscriptions (canonical_key);
                CREATE UNIQUE INDEX idx_collection_subscription_items_key
                    ON collection_subscription_items (subscription_id, entry_key);
                """);
        }

        db.Execute("""
            CREATE INDEX IF NOT EXISTS idx_collection_subscriptions_due
                ON collection_subscriptions (auto_check_enabled, next_check_utc);
            CREATE INDEX IF NOT EXISTS idx_collection_subscription_items_pending
                ON collection_subscription_items (subscription_id, is_present, state);
            """);
        transaction.Commit();
    }

    private static bool RequiresCollectionKeyMigration(HistoryDatabase db)
    {
        if (!HasCollectionKeyIndex(db, "collection_subscriptions",
                "idx_collection_subscriptions_canonical_key", ["canonical_key"])
            || !HasCollectionKeyIndex(db, "collection_subscription_items",
                "idx_collection_subscription_items_key", ["subscription_id", "entry_key"]))
        {
            return true;
        }

        // Valid unique indexes already guarantee there are no duplicate normalized
        // keys. Only legacy blank or untrimmed keys still require the merge pass.
        return db.Scalar("""
            SELECT EXISTS (
                SELECT 1 FROM collection_subscriptions
                WHERE canonical_key IS NULL OR TRIM(canonical_key) = ''
                   OR canonical_key <> TRIM(canonical_key)
            ) OR EXISTS (
                SELECT 1 FROM collection_subscription_items
                WHERE entry_key IS NULL OR TRIM(entry_key) = ''
                   OR entry_key <> TRIM(entry_key)
            )
            """) is 1L;
    }

    private static bool HasCollectionKeyIndex(
        HistoryDatabase db,
        string tableName,
        string indexName,
        IReadOnlyList<string> expectedColumns)
    {
        if (db.Scalar("""
                SELECT 1 FROM pragma_index_list($tableName)
                WHERE name = $indexName AND "unique" = 1 AND partial = 0
                """, ("$tableName", tableName), ("$indexName", indexName)) is null)
            return false;

        using var columns = db.Command("""
            SELECT name, coll FROM pragma_index_xinfo($indexName) WHERE key = 1 ORDER BY seqno
            """, ("$indexName", indexName));
        using var reader = columns.ExecuteReader();
        foreach (var expectedColumn in expectedColumns)
        {
            if (!reader.Read()
                || !string.Equals(ReadString(reader, 0), expectedColumn, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ReadString(reader, 1), "BINARY", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return !reader.Read();
    }

    // Creation and legacy ALTER TABLE share one column definition per persisted field.
    private static void EnsureTable(HistoryDatabase db, string name, Dictionary<string, string> columns)
    {
        var definitions = string.Join(", ", columns.Select(pair => $"{pair.Key} {pair.Value}"));
        db.Execute($"CREATE TABLE IF NOT EXISTS {name} (id INTEGER PRIMARY KEY AUTOINCREMENT, {definitions})");
        EnsureTableColumns(db.Connection, name, columns, db.Transaction);
    }

    private static void EnsureTables(HistoryDatabase db)
    {
        EnsureTable(db, "collection_subscriptions", new()
        {
            ["canonical_key"] = "TEXT NOT NULL DEFAULT ''",
            ["source_url"] = "TEXT NOT NULL DEFAULT ''",
            ["platform"] = "TEXT NOT NULL DEFAULT ''",
            ["title"] = "TEXT NOT NULL DEFAULT ''",
            ["output_directory"] = "TEXT NOT NULL DEFAULT ''",
            ["format"] = "TEXT NOT NULL DEFAULT 'mp4'",
            ["quality"] = "TEXT NOT NULL DEFAULT 'best'",
            ["subtitle"] = "TEXT NOT NULL DEFAULT 'none'",
            ["batch_id"] = "TEXT NOT NULL DEFAULT ''",
            ["batch_name"] = "TEXT NOT NULL DEFAULT ''",
            ["auto_check_enabled"] = "INTEGER NOT NULL DEFAULT 1",
            ["check_interval_minutes"] = "INTEGER NOT NULL DEFAULT 1440",
            ["last_attempt_utc"] = "TEXT",
            ["last_success_utc"] = "TEXT",
            ["next_check_utc"] = "TEXT",
            ["failure_message"] = "TEXT NOT NULL DEFAULT ''",
            ["created_at_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["updated_at_utc"] = "TEXT NOT NULL DEFAULT ''"
        });

        EnsureTable(db, "collection_subscription_items", new()
        {
            ["subscription_id"] = "INTEGER NOT NULL DEFAULT 0",
            ["entry_key"] = "TEXT NOT NULL DEFAULT ''",
            ["entry_id"] = "TEXT NOT NULL DEFAULT ''",
            ["url"] = "TEXT NOT NULL DEFAULT ''",
            ["title"] = "TEXT NOT NULL DEFAULT ''",
            ["position"] = "INTEGER NOT NULL DEFAULT 0",
            ["local_sequence"] = "INTEGER NOT NULL DEFAULT 0",
            ["state"] = "TEXT NOT NULL DEFAULT 'Known'",
            ["is_present"] = "INTEGER NOT NULL DEFAULT 1",
            ["first_seen_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["last_seen_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["state_changed_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["updated_at_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["task_id"] = "TEXT NOT NULL DEFAULT ''"
        });
    }

    private static void NormalizeLegacyCollectionKeys(HistoryDatabase db)
        => db.Execute("""
            UPDATE collection_subscriptions
            SET canonical_key = CASE
                WHEN TRIM(COALESCE(canonical_key, '')) = '' THEN 'legacy:subscription:' || id
                ELSE TRIM(canonical_key)
            END;
            UPDATE collection_subscription_items
            SET entry_key = CASE
                WHEN TRIM(COALESCE(entry_key, '')) = '' THEN 'legacy:item:' || id
                ELSE TRIM(entry_key)
            END;
            """);

    private static void MergeDuplicateCollectionSubscriptions(HistoryDatabase db)
    {
        var duplicateKeys = db.Query("""
            SELECT canonical_key FROM collection_subscriptions GROUP BY canonical_key HAVING COUNT(*) > 1
            """, row => ReadString(row, 0));
        foreach (var canonicalKey in duplicateKeys)
        {
            var rows = db.Query($"""
                SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions WHERE canonical_key = $key
                """, ReadCollectionSubscription, ("$key", canonicalKey));
            var ordered = rows
                .OrderByDescending(row => row.UpdatedAtUtc)
                .ThenByDescending(row => row.LastSuccessUtc)
                .ThenByDescending(row => row.Id)
                .ToList();
            var keeper = ordered[0];
            keeper.SourceUrl = FirstNonEmptyCollectionValue(ordered, row => row.SourceUrl);
            keeper.Platform = FirstNonEmptyCollectionValue(ordered, row => row.Platform);
            keeper.Title = FirstNonEmptyCollectionValue(ordered, row => row.Title);
            keeper.OutputDirectory = FirstNonEmptyCollectionValue(ordered, row => row.OutputDirectory);
            keeper.Format = FirstNonEmptyCollectionValue(ordered, row => row.Format, "mp4");
            keeper.Quality = FirstNonEmptyCollectionValue(ordered, row => row.Quality, "best");
            keeper.Subtitle = FirstNonEmptyCollectionValue(ordered, row => row.Subtitle, "none");
            keeper.BatchId = FirstNonEmptyCollectionValue(ordered, row => row.BatchId);
            keeper.BatchName = FirstNonEmptyCollectionValue(ordered, row => row.BatchName);
            keeper.LastAttemptUtc = ordered.Max(row => row.LastAttemptUtc);
            keeper.LastSuccessUtc = ordered.Max(row => row.LastSuccessUtc);
            keeper.NextCheckUtc = ordered.Max(row => row.NextCheckUtc);
            keeper.FailureMessage = ordered
                .OrderByDescending(row => row.LastAttemptUtc)
                .Select(row => row.FailureMessage)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            keeper.CreatedAtUtc = MinNonDefaultCollectionDate(ordered.Select(row => row.CreatedAtUtc));
            keeper.UpdatedAtUtc = ordered.Max(row => row.UpdatedAtUtc);

            foreach (var duplicate in rows.Where(row => row.Id != keeper.Id))
            {
                db.Execute("""
                    UPDATE collection_subscription_items SET subscription_id = $keeper WHERE subscription_id = $id;
                    DELETE FROM collection_subscriptions WHERE id = $id;
                    """, ("$keeper", keeper.Id), ("$id", duplicate.Id));
            }

            using var update = db.Command($"""
                UPDATE collection_subscriptions SET {SettingsAssignment},
                    last_attempt_utc = $attempt, last_success_utc = $success, next_check_utc = $next,
                    failure_message = $failure, created_at_utc = $created, updated_at_utc = $updated
                WHERE id = $id
                """, ("$attempt", ToCollectionDbValue(keeper.LastAttemptUtc)), ("$success", ToCollectionDbValue(keeper.LastSuccessUtc)),
                ("$next", ToCollectionDbValue(keeper.NextCheckUtc)), ("$failure", keeper.FailureMessage),
                ("$created", FormatCollectionDateOrEmpty(keeper.CreatedAtUtc)), ("$updated", FormatCollectionDateOrEmpty(keeper.UpdatedAtUtc)),
                ("$id", keeper.Id));
            AddCollectionSubscriptionSettingsParameters(update, keeper);
            update.ExecuteNonQuery();
        }
    }

    private static void MergeDuplicateCollectionItems(HistoryDatabase db)
    {
        var keys = db.Query("""
            SELECT subscription_id, entry_key FROM collection_subscription_items
            GROUP BY subscription_id, entry_key HAVING COUNT(*) > 1
            """, row => (SubscriptionId: ReadNonNegativeInt64(row, 0), EntryKey: ReadString(row, 1)));

        foreach (var duplicateKey in keys)
        {
            var rows = db.Query($"""
                SELECT {CollectionSubscriptionItemColumns} FROM collection_subscription_items
                WHERE subscription_id = $subscription AND entry_key = $key
                """, ReadCollectionSubscriptionItem, ("$subscription", duplicateKey.SubscriptionId), ("$key", duplicateKey.EntryKey));
            var stateWinner = rows
                .OrderByDescending(row => GetCollectionItemMigrationStatePriority(row.State))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(row.TaskId))
                .ThenByDescending(row => row.StateChangedUtc)
                .ThenByDescending(row => row.Id)
                .First();
            var metadataRows = rows
                .OrderByDescending(row => row.UpdatedAtUtc)
                .ThenByDescending(row => row.Id)
                .ToList();
            var metadataWinner = metadataRows[0];
            var merged = new CollectionSubscriptionItem
            {
                Id = stateWinner.Id,
                SubscriptionId = duplicateKey.SubscriptionId,
                EntryKey = duplicateKey.EntryKey,
                EntryId = FirstNonEmptyCollectionValue(metadataRows, row => row.EntryId),
                Url = FirstNonEmptyCollectionValue(metadataRows, row => row.Url),
                Title = FirstNonEmptyCollectionValue(metadataRows, row => row.Title),
                Position = metadataWinner.Position,
                LocalSequence = rows.Where(row => row.LocalSequence > 0)
                    .Select(row => row.LocalSequence)
                    .DefaultIfEmpty(metadataWinner.LocalSequence)
                    .Min(),
                State = stateWinner.State,
                IsPresent = rows.Any(row => row.IsPresent),
                FirstSeenUtc = MinNonDefaultCollectionDate(rows.Select(row => row.FirstSeenUtc)),
                LastSeenUtc = rows.Max(row => row.LastSeenUtc),
                StateChangedUtc = stateWinner.StateChangedUtc,
                UpdatedAtUtc = rows.Max(row => row.UpdatedAtUtc),
                TaskId = stateWinner.TaskId
            };

            WriteMergedCollectionItem(merged, db);
            foreach (var duplicate in rows.Where(row => row.Id != merged.Id))
                db.Execute("DELETE FROM collection_subscription_items WHERE id = $id", ("$id", duplicate.Id));
        }
    }

    private static void WriteMergedCollectionItem(CollectionSubscriptionItem item, HistoryDatabase db)
    {
        using var update = db.Command("""
            UPDATE collection_subscription_items
            SET subscription_id = $subscriptionId,
                entry_key = $entryKey,
                entry_id = $entryId,
                url = $url,
                title = $title,
                position = $position,
                local_sequence = $localSequence,
                state = $state,
                is_present = $isPresent,
                first_seen_utc = $firstSeenUtc,
                last_seen_utc = $lastSeenUtc,
                state_changed_utc = $stateChangedUtc,
                updated_at_utc = $updatedAtUtc,
                task_id = $taskId
            WHERE id = $id
            """);
        update.Parameters.AddWithValue("$subscriptionId", item.SubscriptionId);
        update.Parameters.AddWithValue("$entryKey", item.EntryKey);
        update.Parameters.AddWithValue("$entryId", item.EntryId);
        update.Parameters.AddWithValue("$url", item.Url);
        update.Parameters.AddWithValue("$title", item.Title);
        update.Parameters.AddWithValue("$position", item.Position);
        update.Parameters.AddWithValue("$localSequence", item.LocalSequence);
        update.Parameters.AddWithValue("$state", item.State.ToString());
        update.Parameters.AddWithValue("$isPresent", item.IsPresent ? 1 : 0);
        update.Parameters.AddWithValue("$firstSeenUtc", FormatCollectionDateOrEmpty(item.FirstSeenUtc));
        update.Parameters.AddWithValue("$lastSeenUtc", FormatCollectionDateOrEmpty(item.LastSeenUtc));
        update.Parameters.AddWithValue("$stateChangedUtc", FormatCollectionDateOrEmpty(item.StateChangedUtc));
        update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDateOrEmpty(item.UpdatedAtUtc));
        update.Parameters.AddWithValue("$taskId", item.TaskId);
        update.Parameters.AddWithValue("$id", item.Id);
        update.ExecuteNonQuery();
    }

    private static string FirstNonEmptyCollectionValue<T>(
        IEnumerable<T> values,
        Func<T, string> selector,
        string fallback = "")
        => values.Select(selector).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim()
           ?? fallback;

    private static DateTimeOffset MinNonDefaultCollectionDate(IEnumerable<DateTimeOffset> values)
        => values.Where(value => value != default).DefaultIfEmpty(DateTimeOffset.MinValue).Min();

    private static int GetCollectionItemMigrationStatePriority(CollectionSubscriptionItemState state)
        => state switch
        {
            CollectionSubscriptionItemState.Downloaded => 6,
            CollectionSubscriptionItemState.Queued => 5,
            CollectionSubscriptionItemState.Failed => 4,
            CollectionSubscriptionItemState.New => 3,
            CollectionSubscriptionItemState.Ignored => 2,
            _ => 1
        };
}

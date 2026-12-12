using Microsoft.Data.Sqlite;
using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

/// <summary>Reuse a statement per operation and bind only changing values within each transaction.</summary>
internal sealed class CollectionItemWriter(HistoryDatabase db)
{
    public void Apply(long subscriptionId, CollectionSnapshot.Changes changes, DateTimeOffset observedAtUtc)
    {
        var timestamp = FormatCollectionDate(observedAtUtc);
        using var refresh = db.Command("""
            UPDATE collection_subscription_items
            SET entry_id = COALESCE(NULLIF($entryId, ''), entry_id),
                url = COALESCE(NULLIF($url, ''), url),
                title = COALESCE(NULLIF($title, ''), title),
                position = $position, is_present = 1, last_seen_utc = $time, updated_at_utc = $time
            WHERE id = $id
            """, ("$time", timestamp), ("$id", null));
        using var insert = db.Command("""
            INSERT INTO collection_subscription_items (
                subscription_id, entry_key, entry_id, url, title, position, local_sequence,
                state, is_present, first_seen_utc, last_seen_utc, state_changed_utc, updated_at_utc, task_id)
            VALUES ($subscription, $key, $entryId, $url, $title, $position, $sequence,
                $state, 1, $time, $time, $time, $time, '')
            """, ("$subscription", subscriptionId), ("$state", changes.InitialState.ToString()),
            ("$time", timestamp), ("$key", null), ("$sequence", null));
        foreach (var command in new[] { refresh, insert })
        {
            command.Parameters.Add("$entryId", SqliteType.Text);
            command.Parameters.Add("$url", SqliteType.Text);
            command.Parameters.Add("$title", SqliteType.Text);
            command.Parameters.Add("$position", SqliteType.Integer);
        }

        foreach (var (entry, existingId, sequence) in changes.Observations)
        {
            var command = existingId is null ? insert : refresh;
            var values = command.Parameters;
            if (existingId is { } id)
                values["$id"].Value = id;
            else
            {
                values["$key"].Value = entry.EntryKey;
                values["$sequence"].Value = sequence;
            }
            values["$entryId"].Value = entry.EntryId;
            values["$url"].Value = entry.Url;
            values["$title"].Value = entry.Title;
            values["$position"].Value = entry.Position;
            command.ExecuteNonQuery();
        }

        if (changes.MissingIds.Count != 0)
            db.Execute("""
                UPDATE collection_subscription_items SET is_present = 0, updated_at_utc = $time
                WHERE id IN (SELECT value FROM json_each($ids))
                """, ("$time", timestamp), ("$ids", System.Text.Json.JsonSerializer.Serialize(changes.MissingIds)));
    }

    public int UpdateStates(long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates, DateTimeOffset changedAtUtc)
    {
        if (updates.Count == 0)
            return 0;
        using var command = db.Command("""
            UPDATE collection_subscription_items
            SET state_changed_utc = CASE WHEN state <> $state THEN $time ELSE state_changed_utc END,
                state = $state, task_id = COALESCE($taskId, task_id), updated_at_utc = $time
            WHERE subscription_id = $subscription AND entry_key = $key
              AND ($expected IS NULL OR task_id = $expected)
            """, ("$subscription", subscriptionId), ("$time", FormatCollectionDate(changedAtUtc)));
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var state = command.Parameters.Add("$state", SqliteType.Text);
        var task = command.Parameters.Add("$taskId", SqliteType.Text);
        var expected = command.Parameters.Add("$expected", SqliteType.Text);
        var affected = 0;
        foreach (var update in updates)
        {
            key.Value = update.EntryKey;
            state.Value = update.State.ToString();
            task.Value = (object?)update.TaskId ?? DBNull.Value;
            expected.Value = (object?)update.ExpectedTaskId ?? DBNull.Value;
            affected += command.ExecuteNonQuery();
        }
        return affected;
    }
}

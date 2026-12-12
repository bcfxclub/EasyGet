using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

/// <summary>Reads schedules separately so a due check never materializes the item history.</summary>
internal readonly struct CollectionSubscriptionReader(HistoryDatabase db)
{
    private const string ItemOrder = "local_sequence, position, id";
    private const string Selection = $"SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions";

    public List<CollectionSubscription> ReadAll()
    {
        var subscriptions = ReadSchedules();
        if (subscriptions.Count == 0)
            return subscriptions;

        // A single ordered scan replaces one command and sort per subscription.
        var parents = subscriptions.ToDictionary(s => s.Id);
        using var command = db.Command($"""
            SELECT {CollectionSubscriptionItemColumns} FROM collection_subscription_items
            ORDER BY subscription_id, {ItemOrder}
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var item = ReadCollectionSubscriptionItem(reader);
            if (parents.TryGetValue(item.SubscriptionId, out var parent))
                parent.Items.Add(item);
        }
        return subscriptions;
    }

    public List<CollectionSubscription> ReadSchedules()
        => db.Query($"{Selection} ORDER BY title COLLATE NOCASE, id", ReadCollectionSubscription);

    public CollectionSubscription? Read(long id, bool includeItems = true)
        => ReadOne($"{Selection} WHERE id = $key LIMIT 1", id, includeItems);

    public CollectionSubscription? ReadByKey(string key, bool includeItems = true)
        => ReadOne($"{Selection} WHERE canonical_key = $key ORDER BY id LIMIT 1", key, includeItems);

    private CollectionSubscription? ReadOne(string sql, object key, bool includeItems)
    {
        var result = db.Query(sql, ReadCollectionSubscription, ("$key", key)).FirstOrDefault();
        if (includeItems && result is not null)
            result.Items = ReadItems(result.Id);
        return result;
    }

    public List<CollectionSubscriptionItem> ReadItems(long id)
        => db.Query($"""
            SELECT {CollectionSubscriptionItemColumns} FROM collection_subscription_items
            WHERE subscription_id = $id ORDER BY {ItemOrder}
            """, ReadCollectionSubscriptionItem, ("$id", id));

    // Snapshot comparison only consumes these four values. Historical timestamps, titles,
    // URLs and task bindings remain stored and are read once after the commit.
    public List<CollectionSubscriptionItem> ReadIdentities(long id)
        => db.Query("""
            SELECT id, entry_key, local_sequence, is_present FROM collection_subscription_items
            WHERE subscription_id = $id ORDER BY local_sequence, position, id
            """, reader => new CollectionSubscriptionItem
        {
            Id = HistorySqlite.ReadNonNegativeInt64(reader, 0),
            EntryKey = HistorySqlite.ReadString(reader, 1),
            LocalSequence = (int)Math.Min(int.MaxValue, HistorySqlite.ReadNonNegativeInt64(reader, 2)),
            IsPresent = HistorySqlite.ReadNonNegativeInt64(reader, 3) != 0
        }, ("$id", id));
}

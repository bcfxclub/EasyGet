using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>A validated, ordered snapshot. A returning entry keeps its identity, sequence and task state.</summary>
internal sealed class CollectionSnapshot
{
    internal readonly record struct Entry(string EntryKey, string EntryId, string Url, string Title, int Position, int LocalSequence);
    internal readonly record struct Observation(Entry Entry, long? ExistingId, int LocalSequence);
    internal sealed record Changes(
        IReadOnlyList<Observation> Observations,
        IReadOnlyList<long> MissingIds,
        CollectionSubscriptionItemState InitialState,
        IReadOnlySet<string> NewKeys);

    private readonly IReadOnlyList<Entry> _entries;
    private readonly IReadOnlySet<string> _keys;

    private CollectionSnapshot(IReadOnlyList<Entry> entries, IReadOnlySet<string> keys)
    {
        _entries = entries;
        _keys = keys;
    }

    public static CollectionSnapshot Create(IEnumerable<CollectionSubscriptionItemSnapshot> items)
    {
        var normalized = new List<Entry>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in items)
        {
            if (source is null)
                throw new ArgumentException("A collection snapshot cannot contain null entries.", nameof(items));
            var entryId = source.EntryId?.Trim() ?? "";
            var url = source.Url?.Trim() ?? "";
            var entryKey = source.EntryKey?.Trim() ?? "";
            if (entryKey.Length == 0)
                entryKey = entryId.Length > 0 ? entryId : url;
            if (entryKey.Length == 0)
                throw new ArgumentException("Each collection entry needs a stable key, id, or URL.", nameof(items));
            if (!keys.Add(entryKey))
                throw new ArgumentException($"The collection snapshot contains duplicate entry key '{entryKey}'.", nameof(items));

            normalized.Add(new Entry(entryKey, entryId, url, source.Title?.Trim() ?? "",
                source.Position > 0 ? source.Position : normalized.Count + 1,
                Math.Max(0, source.LocalSequence)));
        }

        return new CollectionSnapshot(normalized, keys);
    }

    public Changes CompareWith(IReadOnlyList<CollectionSubscriptionItem> existingItems, bool isBaseline)
    {
        var existingByKey = existingItems.ToDictionary(item => item.EntryKey, StringComparer.Ordinal);
        var nextSequence = existingItems.Count == 0 ? 1 : existingItems.Max(item => item.LocalSequence) + 1;
        var observations = new List<Observation>(_entries.Count);
        var newKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            if (existingByKey.TryGetValue(entry.EntryKey, out var existing))
            {
                observations.Add(new Observation(entry, existing.Id, existing.LocalSequence));
                continue;
            }

            var sequence = entry.LocalSequence > 0 ? entry.LocalSequence : nextSequence;
            nextSequence = Math.Max(nextSequence, sequence + 1);
            observations.Add(new Observation(entry, null, sequence));
            if (!isBaseline)
                newKeys.Add(entry.EntryKey);
        }

        var missingIds = existingItems
            .Where(item => item.IsPresent && !_keys.Contains(item.EntryKey))
            .Select(item => item.Id)
            .ToArray();
        var initialState = isBaseline ? CollectionSubscriptionItemState.Known : CollectionSubscriptionItemState.New;
        return new Changes(observations, missingIds, initialState, newKeys);
    }
}

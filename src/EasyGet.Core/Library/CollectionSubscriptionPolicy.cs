using System.Globalization;
using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Normalizes subscription input and preserves stored user preferences across a new baseline.</summary>
internal static class CollectionSubscriptionPolicy
{
    private const int DefaultCheckIntervalMinutes = 24 * 60;
    public const int MaximumCheckIntervalMinutes = 365 * 24 * 60;

    public static CollectionSubscription NormalizeSettings(CollectionSubscription source)
    {
        var canonicalKey = RequireText(source.CanonicalKey, nameof(source.CanonicalKey));
        var sourceUrl = RequireText(source.SourceUrl, nameof(source.SourceUrl));
        return new CollectionSubscription
        {
            Id = source.Id,
            CanonicalKey = canonicalKey,
            SourceUrl = sourceUrl,
            Platform = NormalizeText(source.Platform),
            Title = NormalizeText(source.Title),
            OutputDirectory = NormalizeText(source.OutputDirectory),
            Format = NormalizeText(source.Format, "mp4"),
            Quality = NormalizeText(source.Quality, "best"),
            Subtitle = NormalizeText(source.Subtitle, "none"),
            BatchId = NormalizeText(source.BatchId),
            BatchName = NormalizeText(source.BatchName),
            AutoCheckEnabled = source.AutoCheckEnabled,
            CheckInterval = TimeSpan.FromMinutes(IntervalMinutes(source.CheckInterval))
        };
    }

    public static void ResolveUpsert(CollectionSubscription normalized, long id, CollectionSubscription? existing)
    {
        normalized.Id = id;
        if (existing is null)
        {
            normalized.BatchId = ResolveBatchId(normalized.BatchId, null, id);
            normalized.BatchName = ResolveBatchName(normalized.BatchName, null, normalized.Title);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(normalized.Platform))
                normalized.Platform = existing.Platform;
            if (string.IsNullOrWhiteSpace(normalized.Title))
                normalized.Title = existing.Title;
            if (!string.IsNullOrWhiteSpace(existing.OutputDirectory))
                normalized.OutputDirectory = existing.OutputDirectory;
            normalized.Format = existing.Format;
            normalized.Quality = existing.Quality;
            normalized.Subtitle = existing.Subtitle;
            normalized.AutoCheckEnabled = existing.AutoCheckEnabled;
            normalized.CheckInterval = existing.CheckInterval;
            normalized.BatchId = ResolveBatchId(existing.BatchId, normalized.BatchId, id);
            normalized.BatchName = ResolveBatchName(existing.BatchName, normalized.BatchName, normalized.Title);
        }
    }

    public static DateTimeOffset? ResolveSettingsChange(
        CollectionSubscription normalized, CollectionSubscription existing, DateTimeOffset now)
    {
        normalized.BatchId = ResolveBatchId(normalized.BatchId, existing.BatchId, normalized.Id);
        normalized.BatchName = ResolveBatchName(normalized.BatchName, existing.BatchName, normalized.Title);
        if (!normalized.AutoCheckEnabled)
            return null;
        if (!existing.AutoCheckEnabled || existing.NextCheckUtc is null)
            return now;
        return IntervalMinutes(normalized.CheckInterval) == IntervalMinutes(existing.CheckInterval)
            ? existing.NextCheckUtc
            : CalculateNextCheckUtc(true, existing.LastAttemptUtc ?? now, normalized.CheckInterval);
    }

    public static List<CollectionSubscriptionItemStateUpdate> NormalizeStateUpdates(
        IEnumerable<CollectionSubscriptionItemStateUpdate> updates)
    {
        var byKey = new Dictionary<string, CollectionSubscriptionItemStateUpdate>(StringComparer.Ordinal);
        foreach (var update in updates)
        {
            if (update is null)
                throw new ArgumentException("A state update cannot be null.", nameof(updates));
            var key = RequireText(update.EntryKey, nameof(update.EntryKey));
            if (!Enum.IsDefined(update.State))
                throw new ArgumentOutOfRangeException(nameof(updates), "The collection item state is invalid.");
            byKey[key] = new CollectionSubscriptionItemStateUpdate
            {
                EntryKey = key,
                State = update.State,
                TaskId = update.TaskId?.Trim(),
                ExpectedTaskId = update.ExpectedTaskId?.Trim()
            };
        }

        return byKey.Values.ToList();
    }

    public static int IntervalMinutes(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero || double.IsNaN(interval.TotalMinutes))
            return DefaultCheckIntervalMinutes;
        return (int)Math.Clamp(
            Math.Ceiling(interval.TotalMinutes),
            1,
            MaximumCheckIntervalMinutes);
    }

    public static DateTimeOffset? CalculateNextCheckUtc(
        bool autoCheckEnabled,
        DateTimeOffset attemptedAtUtc,
        TimeSpan interval)
        => autoCheckEnabled
            ? attemptedAtUtc.AddMinutes(IntervalMinutes(interval))
            : null;

    private static string ResolveBatchId(string requestedBatchId, string? existingBatchId, long subscriptionId)
    {
        if (!string.IsNullOrWhiteSpace(requestedBatchId))
            return requestedBatchId.Trim();
        if (!string.IsNullOrWhiteSpace(existingBatchId))
            return existingBatchId.Trim();
        return $"collection-subscription-{subscriptionId.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string ResolveBatchName(string requestedBatchName, string? existingBatchName, string title)
    {
        if (!string.IsNullOrWhiteSpace(requestedBatchName))
            return requestedBatchName.Trim();
        return string.IsNullOrWhiteSpace(existingBatchName)
            ? title
            : existingBatchName.Trim();
    }

    public static string RequireText(string? value, string parameterName)
    {
        var normalized = NormalizeText(value);
        if (normalized.Length == 0)
            throw new ArgumentException("The value cannot be empty.", parameterName);
        return normalized;
    }

    private static string NormalizeText(string? value, string fallback = "")
    {
        var normalized = (value ?? "").Trim();
        return normalized.Length == 0 ? fallback : normalized;
    }
}

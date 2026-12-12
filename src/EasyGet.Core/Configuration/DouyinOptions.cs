using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Shared validation for Douyin download modes, recording options and naming templates.</summary>
internal static class DouyinOptions
{
    private static readonly string[] SupportedModes = ["post", "like", "mix", "music", "collect", "collectmix"];
    private static readonly string[] SupportedAuthorDirectoryModes =
        ["nickname", "sec_uid", "nickname_uid", "user_sec_uid"];
    internal static readonly string[] TemplateVariableNames =
    [
        "id",
        "title",
        "author",
        "author_id",
        "date",
        "year",
        "month",
        "day",
        "time",
        "hour",
        "minute",
        "second",
        "timestamp",
        "type",
        "mode"
    ];
    private static readonly HashSet<string> TemplateVariables = new(
        TemplateVariableNames,
        StringComparer.Ordinal);
    private static readonly char[] UnsafeTemplateCharacters =
    [
        '/',
        '\\',
        ':',
        '*',
        '?',
        '"',
        '<',
        '>',
        '|',
        '#'
    ];

    public static void Normalize(AppConfig config, AppConfig defaults)
    {
        config.DouyinMode = NormalizeMode(config.DouyinMode, defaults.DouyinMode);
        config.DouyinLimit = Math.Max(0, config.DouyinLimit);
        config.DouyinMaxComments = Math.Max(0, config.DouyinMaxComments);
        config.DouyinCommentPageSize = Math.Clamp(
            config.DouyinCommentPageSize,
            1,
            AppConfig.MaxDouyinCommentPageSize);
        config.DouyinLiveMaxDurationSeconds = Math.Max(0, config.DouyinLiveMaxDurationSeconds);
        config.DouyinLiveChunkSize = config.DouyinLiveChunkSize > 0
            ? config.DouyinLiveChunkSize
            : AppConfig.DefaultDouyinLiveChunkSize;
        config.DouyinLiveIdleTimeoutSeconds = config.DouyinLiveIdleTimeoutSeconds > 0
            ? config.DouyinLiveIdleTimeoutSeconds
            : AppConfig.DefaultDouyinLiveIdleTimeoutSeconds;
        config.DouyinFilenameTemplate = NormalizeTemplate(config.DouyinFilenameTemplate);
        config.DouyinFolderTemplate = NormalizeTemplate(config.DouyinFolderTemplate);
        config.DouyinAuthorDirectoryMode = NormalizeAuthorDirectoryMode(
            config.DouyinAuthorDirectoryMode,
            defaults.DouyinAuthorDirectoryMode);
        config.DouyinStartTime = config.DouyinStartTime?.Trim() ?? "";
        config.DouyinEndTime = config.DouyinEndTime?.Trim() ?? "";
    }

    internal static string NormalizeMode(string? value, string defaultValue = "post")
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        var normalizedModes = new List<string>();
        foreach (var rawMode in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var mode = SupportedModes.FirstOrDefault(
                supported => string.Equals(rawMode, supported, StringComparison.OrdinalIgnoreCase));
            if (mode is null)
                return defaultValue;
            if (!normalizedModes.Contains(mode, StringComparer.Ordinal))
                normalizedModes.Add(mode);
        }

        if (normalizedModes.Count == 0)
            return defaultValue;

        var containsCollectionMode = normalizedModes.Any(mode => mode is "collect" or "collectmix");
        if (containsCollectionMode && normalizedModes.Count > 1)
            return defaultValue;

        return string.Join(",", normalizedModes);
    }

    internal static string NormalizeAuthorDirectoryMode(string? value, string defaultValue = "nickname")
    {
        var candidate = value?.Trim();
        return SupportedAuthorDirectoryModes.FirstOrDefault(
            mode => mode.Equals(candidate, StringComparison.OrdinalIgnoreCase)) ?? defaultValue;
    }

    internal static string NormalizeTemplate(string? value)
    {
        var candidate = value?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return AppConfig.DefaultDouyinTemplate;

        if (candidate.Length > 200
            || candidate.IndexOfAny(UnsafeTemplateCharacters) >= 0
            || candidate.Any(char.IsControl)
            || candidate.Contains("..", StringComparison.Ordinal))
        {
            return AppConfig.DefaultDouyinTemplate;
        }

        var hasId = false;
        for (var index = 0; index < candidate.Length;)
        {
            var current = candidate[index];
            if (current == '}')
                return AppConfig.DefaultDouyinTemplate;

            if (current != '{')
            {
                index++;
                continue;
            }

            var closeIndex = candidate.IndexOf('}', index + 1);
            if (closeIndex < 0)
                return AppConfig.DefaultDouyinTemplate;

            var variable = candidate.Substring(index + 1, closeIndex - index - 1);
            if (variable.Length == 0
                || variable.Contains('{', StringComparison.Ordinal)
                || variable.Contains('}', StringComparison.Ordinal)
                || !TemplateVariables.Contains(variable))
            {
                return AppConfig.DefaultDouyinTemplate;
            }

            hasId |= string.Equals(variable, "id", StringComparison.Ordinal);
            index = closeIndex + 1;
        }

        return hasId ? candidate : AppConfig.DefaultDouyinTemplate;
    }
}

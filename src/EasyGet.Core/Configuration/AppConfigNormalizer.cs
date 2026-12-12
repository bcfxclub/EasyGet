using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Normalizes in-memory settings with defaults supplied by the host.</summary>
internal static class AppConfigNormalizer
{
    public static void Normalize(AppConfig config, AppConfig defaults)
    {
        DownloadDirectories.Normalize(config, defaults.DefaultDownloadPath);
        NormalizeMedia(config, defaults);
        NormalizePerformance(config, defaults);
        DouyinOptions.Normalize(config, defaults);
        NormalizeTheme(config);
        NormalizeWindowState(config);
        config.ConfigVersion = AppConfig.CurrentConfigVersion;
    }

    private static void NormalizeMedia(AppConfig config, AppConfig defaults)
    {
        config.DefaultFormat = NormalizeOption(config.DefaultFormat, MediaOptions.SupportedFormats, defaults.DefaultFormat);
        config.DefaultQuality = NormalizeOption(config.DefaultQuality, MediaOptions.SupportedQualities, defaults.DefaultQuality);
        config.DefaultSubtitle = NormalizeOption(config.DefaultSubtitle, MediaOptions.SupportedSubtitles, defaults.DefaultSubtitle);
        config.ProxyAddress = config.ProxyAddress?.Trim() ?? "";
        config.CookieContent ??= "";
    }

    private static void NormalizePerformance(AppConfig config, AppConfig defaults)
    {
        if (config.ConfigVersion < 3
            && config.MaxConcurrentDownloads == 3
            && config.ConcurrentFragments == 8)
        {
            // v1.2.3 及更早版本的原始默认值。只迁移未调整过的组合，保留用户自定义值。
            config.MaxConcurrentDownloads = defaults.MaxConcurrentDownloads;
            config.ConcurrentFragments = defaults.ConcurrentFragments;
        }

        config.ConcurrentFragments = Math.Clamp(
            config.ConcurrentFragments,
            AppConfig.MinConcurrentFragments,
            AppConfig.MaxConcurrentFragments);

        config.MaxConcurrentDownloads = Math.Clamp(
            config.MaxConcurrentDownloads,
            AppConfig.MinConcurrentDownloadLimit,
            AppConfig.MaxConcurrentDownloadLimit);

        config.GlobalDownloadRateLimitKilobytesPerSecond = Math.Clamp(
            config.GlobalDownloadRateLimitKilobytesPerSecond,
            AppConfig.MinGlobalDownloadRateLimitKilobytesPerSecond,
            AppConfig.MaxGlobalDownloadRateLimitKilobytesPerSecond);

        config.CollectionRefreshIntervalHours = Math.Clamp(
            config.CollectionRefreshIntervalHours,
            AppConfig.MinCollectionRefreshIntervalHours,
            AppConfig.MaxCollectionRefreshIntervalHours);
    }

    private static void NormalizeTheme(AppConfig config)
    {
        config.ThemeColor = string.IsNullOrWhiteSpace(config.ThemeColor)
            ? "Indigo"
            : config.ThemeColor.Trim();

        if (!Enum.GetNames<ThemeKey>().Contains(config.ThemeColor, StringComparer.OrdinalIgnoreCase))
        {
            config.ThemeColor = "Indigo";
        }
    }

    private static string NormalizeOption(string? value, IReadOnlyList<string> supportedValues, string defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        var candidate = value.Trim();
        foreach (var supported in supportedValues)
        {
            if (string.Equals(candidate, supported, StringComparison.OrdinalIgnoreCase))
                return supported;
        }

        return defaultValue;
    }

    private static void NormalizeWindowState(AppConfig config)
    {
        config.Window ??= new WindowState();

        if (!double.IsFinite(config.Window.Left))
            config.Window.Left = double.NaN;

        if (!double.IsFinite(config.Window.Top))
            config.Window.Top = double.NaN;

        config.Window.Width = NormalizeWindowLength(
            config.Window.Width,
            WindowState.MinWidth,
            WindowState.DefaultWidth);

        config.Window.Height = NormalizeWindowLength(
            config.Window.Height,
            WindowState.MinHeight,
            WindowState.DefaultHeight);

        if (config.Window.NativePlacement is { } placement
            && ((long)placement.Right - placement.Left <= 0
                || (long)placement.Bottom - placement.Top <= 0))
        {
            config.Window.NativePlacement = null;
        }
    }

    private static double NormalizeWindowLength(double value, double minValue, double defaultValue)
    {
        if (!double.IsFinite(value) || value <= 0)
            return defaultValue;

        return Math.Max(minValue, value);
    }
}

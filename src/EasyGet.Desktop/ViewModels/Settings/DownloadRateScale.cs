using EasyGet.Models;

namespace EasyGet.ViewModels;

internal static class DownloadRateScale
{
    private static readonly int[] Presets =
    [
        0,
        512,
        1024,
        2048,
        4096,
        8192,
        16384,
        32768,
        65536,
        131072,
        262144,
        524288,
        AppConfig.MaxGlobalDownloadRateLimitKilobytesPerSecond
    ];

    internal static int MaximumStep => Presets.Length - 1;

    internal static int RateAt(int step) => Presets[Math.Clamp(step, 0, MaximumStep)];

    internal static int NearestStep(int rateLimit)
    {
        var normalizedRateLimit = Math.Clamp(
            rateLimit,
            AppConfig.MinGlobalDownloadRateLimitKilobytesPerSecond,
            AppConfig.MaxGlobalDownloadRateLimitKilobytesPerSecond);
        var closestIndex = 0;
        var closestDistance = long.MaxValue;
        for (var index = 0; index < Presets.Length; index++)
        {
            var distance = Math.Abs(
                (long)Presets[index] - normalizedRateLimit);
            if (distance >= closestDistance)
                continue;

            closestIndex = index;
            closestDistance = distance;
        }

        return closestIndex;
    }

    internal static string Display(int rate)
        => rate <= 0
            ? "不限速"
            : rate % 1024 == 0
                ? $"{rate / 1024:N0} MB/s"
                : $"{rate:N0} KB/s";
}

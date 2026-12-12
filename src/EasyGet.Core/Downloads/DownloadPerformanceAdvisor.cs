using EasyGet.Models;

namespace EasyGet.Services;

internal enum DownloadPerformanceRisk
{
    Normal,
    Warning,
    Critical
}

internal sealed record DownloadPerformanceRecommendation(
    int LogicalProcessorCount,
    long MemoryBudgetBytes,
    int RecommendedFragments,
    int RecommendedConcurrentDownloads,
    int ProcessorFragmentBudget,
    int ProcessorConcurrentDownloadsBudget,
    int MemoryFragmentBudget,
    int MemoryConcurrentDownloadsBudget)
{
    internal int RecommendedPeakConnections
        => RecommendedFragments * RecommendedConcurrentDownloads;

    internal DownloadPerformanceRisk EvaluateConfiguredFragments(int configuredFragments)
        => DownloadPerformanceAdvisor.EvaluateRisk(
            DownloadConcurrencyPolicy.ClampFragments(configuredFragments),
            RecommendedFragments);

    internal DownloadPerformanceRisk EvaluateConcurrentDownloads(int concurrentDownloads)
        => DownloadPerformanceAdvisor.EvaluateRisk(
            DownloadConcurrencyPolicy.ClampDownloads(concurrentDownloads),
            RecommendedConcurrentDownloads);

    internal DownloadPerformanceAssessment Assess(
        int configuredFragments,
        int concurrentDownloads)
    {
        var normalizedDownloads = DownloadConcurrencyPolicy.ClampDownloads(concurrentDownloads);
        var normalizedFragments = DownloadConcurrencyPolicy.ClampFragments(configuredFragments);
        var effectiveFragments = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            normalizedFragments,
            normalizedDownloads);
        var recommendedEffectiveFragments = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            RecommendedFragments,
            RecommendedConcurrentDownloads);
        var connectionRisk = DownloadPerformanceAdvisor.EvaluateRisk(
            effectiveFragments * normalizedDownloads,
            recommendedEffectiveFragments * RecommendedConcurrentDownloads);
        var downloadRisk = EvaluateConcurrentDownloads(normalizedDownloads);

        return new DownloadPerformanceAssessment(
            normalizedFragments,
            normalizedDownloads,
            effectiveFragments,
            effectiveFragments < normalizedFragments,
            connectionRisk,
            (DownloadPerformanceRisk)Math.Max((int)downloadRisk, (int)connectionRisk));
    }
}

internal readonly record struct DownloadPerformanceAssessment(
    int ConfiguredFragments,
    int ConcurrentDownloads,
    int EffectiveFragments,
    bool IsSmartLimited,
    DownloadPerformanceRisk ConnectionRisk,
    DownloadPerformanceRisk Risk)
{
    internal int CurrentPeakConnections
        => EffectiveFragments * ConcurrentDownloads;
}

internal static class DownloadPerformanceAdvisor
{
    private const long Gibibyte = 1024L * 1024L * 1024L;
    private const double WarningMultiplier = 1.75;

    internal static DownloadPerformanceRecommendation GetCurrentRecommendation()
        => CreateRecommendation(
            Environment.ProcessorCount,
            GetMemoryBudgetBytes());

    internal static DownloadPerformanceRecommendation CreateRecommendation(
        int logicalProcessorCount,
        long memoryBudgetBytes)
    {
        var processors = Math.Max(1, logicalProcessorCount);
        var normalizedMemory = Math.Max(0, memoryBudgetBytes);
        var (cpuDownloadBudget, cpuFragmentBudget) = processors switch
        {
            <= 2 => (1, 2),
            <= 4 => (2, 4),
            <= 8 => (4, 8),
            <= 12 => (6, 8),
            <= 16 => (8, 8),
            _ => (10, 8)
        };
        var (memoryDownloadBudget, memoryFragmentBudget) = normalizedMemory switch
        {
            <= 0 => (AppConfig.MaxConcurrentDownloadLimit, 8),
            < 4 * Gibibyte => (1, 2),
            < 8 * Gibibyte => (2, 4),
            < 16 * Gibibyte => (6, 8),
            < 24 * Gibibyte => (8, 8),
            _ => (10, 8)
        };
        var recommendedDownloads = DownloadConcurrencyPolicy.ClampDownloads(Math.Min(cpuDownloadBudget, memoryDownloadBudget));
        var recommendedFragments = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            Math.Min(cpuFragmentBudget, memoryFragmentBudget),
            recommendedDownloads);

        return new DownloadPerformanceRecommendation(
            processors,
            normalizedMemory,
            DownloadConcurrencyPolicy.ClampFragments(recommendedFragments),
            recommendedDownloads,
            cpuFragmentBudget,
            cpuDownloadBudget,
            memoryFragmentBudget,
            memoryDownloadBudget);
    }

    internal static DownloadPerformanceRisk EvaluateRisk(int value, int recommendedValue)
    {
        var normalizedRecommendation = Math.Max(1, recommendedValue);
        if (value <= normalizedRecommendation)
            return DownloadPerformanceRisk.Normal;

        var warningUpperBound = GetWarningUpperBound(normalizedRecommendation);
        return value <= warningUpperBound
            ? DownloadPerformanceRisk.Warning
            : DownloadPerformanceRisk.Critical;
    }

    internal static int GetWarningUpperBound(int recommendedValue)
        => (int)Math.Ceiling(Math.Max(1, recommendedValue) * WarningMultiplier);

    private static long GetMemoryBudgetBytes()
    {
        try
        {
            return Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        }
        catch
        {
            return 0;
        }
    }
}

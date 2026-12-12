using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>Converts a hardware recommendation and the user's selected limits into the settings display.</summary>
internal readonly record struct DownloadPerformancePresenter(
    DownloadPerformanceRecommendation Recommendation,
    int ConcurrentFragments,
    int MaxConcurrentDownloads)
{
    public string PerformanceRecommendationText
    {
        get
        {
            var memoryText = GetPerformanceMemoryText();
            return $"本机 {Recommendation.LogicalProcessorCount} 个逻辑处理器 · {memoryText}；"
                   + $"建议 {Recommendation.RecommendedFragments} 分片 / "
                   + $"{Recommendation.RecommendedConcurrentDownloads} 个同时任务";
        }
    }

    public string ConcurrentFragmentsRiskLevel
        => Recommendation
            .EvaluateConfiguredFragments(ConcurrentFragments)
            .ToString();

    public string ConcurrentDownloadsRiskLevel
        => Recommendation
            .EvaluateConcurrentDownloads(MaxConcurrentDownloads)
            .ToString();

    public string ConcurrentFragmentsDescriptionText
    {
        get
        {
            var assessment = GetDownloadPerformanceAssessment();
            return assessment.IsSmartLimited
                ? $"设置范围 1–32；当前会按 {assessment.EffectiveFragments} 分片运行（智能限流）"
                : "单个任务的并行下载分片数（1–32）";
        }
    }

    public string PerformanceRiskLevel
        => GetDownloadPerformanceAssessment().Risk.ToString();

    public string PerformanceStatusText
    {
        get
        {
            var assessment = GetDownloadPerformanceAssessment();
            var statusText = assessment.Risk switch
            {
                DownloadPerformanceRisk.Normal => "当前配置合理",
                DownloadPerformanceRisk.Warning => "当前配置偏高",
                _ => "当前配置过高"
            };
            var smartLimitText = assessment.IsSmartLimited ? "（已智能限流）" : "";
            var impactText = assessment.Risk switch
            {
                DownloadPerformanceRisk.Normal => "",
                DownloadPerformanceRisk.Warning => "，可能增加磁盘与网络波动",
                _ => "，可能导致卡顿、下载失败或平台限流"
            };

            return $"{statusText} · {assessment.ConcurrentDownloads} 个任务 × "
                   + $"实际 {assessment.EffectiveFragments} 分片{smartLimitText}{impactText}";
        }
    }

    public IReadOnlyList<PerformanceEvaluationRow> PerformanceEvaluationRows
    {
        get
        {
            var recommendation = Recommendation;
            var assessment = GetDownloadPerformanceAssessment();
            var configuredFragmentsText = assessment.IsSmartLimited
                ? $"{assessment.ConfiguredFragments} 个（实际 {assessment.EffectiveFragments}）"
                : $"{assessment.ConfiguredFragments} 个";
            var fragmentRationale = assessment.IsSmartLimited
                ? "同时任务数达到 8 后，程序会把实际单任务分片限制为 4"
                : "影响每个下载任务建立的连接数量";
            var memoryReference = recommendation.MemoryBudgetBytes > 0
                ? $"内存预算：{recommendation.MemoryFragmentBudget} 分片 / "
                  + $"{recommendation.MemoryConcurrentDownloadsBudget} 个任务"
                : "未获取，当前仅按处理器预算估算";

            return
            [
                new PerformanceEvaluationRow(
                    "处理器",
                    $"{recommendation.LogicalProcessorCount} 个逻辑处理器",
                    $"CPU 预算：{recommendation.ProcessorFragmentBudget} 分片 / "
                    + $"{recommendation.ProcessorConcurrentDownloadsBudget} 个任务",
                    "解析、合并和后处理会共享处理器资源"),
                new PerformanceEvaluationRow(
                    "运行时内存预算",
                    GetPerformanceMemoryText(),
                    memoryReference,
                    "并发任务会同时占用下载器和媒体合并进程内存"),
                new PerformanceEvaluationRow(
                    "综合建议",
                    $"{recommendation.RecommendedFragments} 分片 / "
                    + $"{recommendation.RecommendedConcurrentDownloads} 个任务",
                    $"建议峰值连接约 {recommendation.RecommendedPeakConnections}",
                    "取 CPU、内存和共享连接策略中更保守的结果"),
                new PerformanceEvaluationRow(
                    "同时任务数",
                    $"{assessment.ConcurrentDownloads} 个",
                    DescribePerformanceRiskRange(recommendation.RecommendedConcurrentDownloads),
                    "直接决定同时运行的下载进程数量",
                    ConcurrentDownloadsRiskLevel),
                new PerformanceEvaluationRow(
                    "单任务分片",
                    configuredFragmentsText,
                    DescribePerformanceRiskRange(recommendation.RecommendedFragments),
                    fragmentRationale,
                    ConcurrentFragmentsRiskLevel),
                new PerformanceEvaluationRow(
                    "总连接预算",
                    $"{assessment.ConcurrentDownloads} × {assessment.EffectiveFragments} = {assessment.CurrentPeakConnections}",
                    DescribePerformanceRiskRange(recommendation.RecommendedPeakConnections),
                    "用于估算网络、磁盘和平台请求压力",
                    assessment.ConnectionRisk.ToString()),
                new PerformanceEvaluationRow(
                    "未自动测速",
                    "磁盘 / 网络 / 前台负载",
                    "结合任务管理器与实际下载稳定性判断",
                    "若磁盘满载、速度剧烈波动或失败率升高，优先降低同时任务数")
            ];
        }
    }

    private string GetPerformanceMemoryText()
        => Recommendation.MemoryBudgetBytes > 0
            ? $"运行时可用内存预算约 {Recommendation.MemoryBudgetBytes / (1024d * 1024d * 1024d):0.#} GB"
            : "内存信息未获取";

    private static string DescribePerformanceRiskRange(int recommendedValue)
    {
        var warningUpperBound = DownloadPerformanceAdvisor.GetWarningUpperBound(recommendedValue);
        return $"正常 ≤ {recommendedValue}；黄色 ≤ {warningUpperBound}；红色 > {warningUpperBound}";
    }

    private DownloadPerformanceAssessment GetDownloadPerformanceAssessment()
        => Recommendation.Assess(
            ConcurrentFragments,
            MaxConcurrentDownloads);
}

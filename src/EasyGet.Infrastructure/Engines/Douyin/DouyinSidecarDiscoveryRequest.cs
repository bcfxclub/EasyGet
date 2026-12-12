using EasyGet.Models;

namespace EasyGet.Services;

internal sealed record DouyinSidecarDiscoveryRequest(
    DouyinDiscoveryType Type,
    string OutputDirectory,
    string Keyword = "",
    int Limit = 30,
    int SearchMax = 50,
    string Cookie = "",
    string Proxy = "")
{
    public static DouyinSidecarDiscoveryRequest FromRequest(DouyinDiscoveryRequest request, AppConfig? config)
    {
        var outputDirectory = NormalizeText(request.OutputDirectory);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Douyin discovery output directory is required.", nameof(request));

        var keyword = NormalizeText(request.Keyword);
        if (request.Type == DouyinDiscoveryType.Search && string.IsNullOrWhiteSpace(keyword))
            throw new ArgumentException("Douyin discovery search keyword is required.", nameof(request));

        var proxy = config is { UseProxy: true }
            ? NormalizeText(config.ProxyAddress)
            : "";

        return new DouyinSidecarDiscoveryRequest(
            Type: request.Type,
            OutputDirectory: outputDirectory,
            Keyword: keyword,
            Limit: Math.Max(0, request.Limit),
            SearchMax: Math.Max(1, request.SearchMax),
            Cookie: NormalizeText(config?.CookieContent),
            Proxy: proxy);
    }

    private static string NormalizeText(string? value, string fallback = "")
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? fallback : normalized;
    }
}

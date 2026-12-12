using System.Diagnostics;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Agent;
using EasyGet.Services.Cookies;
using EasyGet.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace EasyGet.Tests;

/// <summary>Fixed, local workloads. Set EASYGET_BENCHMARK=1 for median timings and allocation counts.</summary>
public sealed class WorkloadTests(ITestOutputHelper output)
{
    private static readonly string[] Links = Enumerable.Range(0, 1000)
        .Select(i => (i % 5) switch
        {
            0 => $"https://www.youtube.com/watch?v=v{i}&list=pl{i / 50}&utm_source=share",
            1 => $"https://www.bilibili.com/video/BV{i}?p=3&spm_id_from=share",
            2 => $"https://www.instagram.com/reel/post{i}/?igshid=demo",
            3 => $"https://media.example.org/lesson{i}.pdf?data=1",
            _ => $"https://media.example.org/stream{i}.m3u8?data=1"
        }).ToArray();

    [Fact]
    public void CompareLocalWorkloads()
    {
        var history = Links.Select((url, id) => new DownloadHistory
        {
            Id = id + 1, Url = url, Title = $"课程 {id}", FilePath = $@"C:\Media\{id}.mp4"
        }).ToArray();
        var text = string.Join('\n', Links.Concat(Links));
        var titles = Links.Select((_, i) => $"第 {i} 课 | 冬季的海岸与森林 4K 🎥").ToArray();
        var requested = Links.Take(100).ToArray();
        var missed = Enumerable.Range(0, 100).Select(i => $"https://missing.invalid/{i}").ToArray();
        var requestUrls = Links.Take(500).ToArray();

        Measure("Platforms", () => Links.Count(url => MediaPlatformResolver.Resolve(url).Id != "generic"), 600);
        Measure("Routing", () => Links.Count(url => DownloadRouteResolver.Resolve(url) == DownloadEngine.YtDlp), 600);
        Measure("Filenames", () => titles.Count(title => DownloadFileNameBuilder.SanitizeResolvedTitle(title).Contains('｜')), 1000);
        Measure("BatchInput", () => BatchInputParser.Parse(text, out _).Count, 1000);
        Measure("HistoryMatch", () => DownloadDuplicateDetector.FindHistoryDuplicateUrls(requested, history).Count, 100);
        Measure("HistoryMiss", () => DownloadDuplicateDetector.FindHistoryDuplicateUrls(missed, history).Count, 0);
        Measure("HistoryGroups", () => HistoryGrouping.Build(history, null).VisibleCount, 1000);
        Measure("AgentScope", () =>
        {
            var agent = new AgentRequest("plan") { Urls = requestUrls };
            return agent.Urls.Count(agent.CanUseCredentials);
        }, 300);
    }

    private void Measure(string name, Func<int> run, int expected)
    {
        Assert.Equal(expected, run());
        if (Environment.GetEnvironmentVariable("EASYGET_BENCHMARK") != "1")
            return;

        const int iterations = 10;
        var samples = new List<(double ms, long bytes)>();
        for (int sample = 0; sample < 9; sample++)
        {
            var start = Stopwatch.GetTimestamp();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var sum = 0;
            for (int i = 0; i < iterations; i++)
                sum += run();
            samples.Add((Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations,
                (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations));
            Assert.Equal(expected * iterations, sum);
        }
        var time = samples.Select(s => s.ms).Order().ElementAt(samples.Count / 2);
        var bytes = samples.Select(s => s.bytes).Order().ElementAt(samples.Count / 2);
        output.WriteLine($"{name,-15} {time,8:F3} ms {bytes,12} B");
    }
}

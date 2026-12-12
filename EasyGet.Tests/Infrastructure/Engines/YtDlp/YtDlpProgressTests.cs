using EasyGet.Services;
using System.Globalization;
using Xunit;

namespace EasyGet.Tests;

public class YtDlpProgressTests
{
    [Theory]
    [InlineData("1048576|67108864|NA|70083923.11|15|downloading", 1048576, 67108864, 1.5625, 70083923.11, 15)]
    [InlineData("75|NA|300|2.5e3|NA|downloading", 75, 300, 25, 2500, 0)]
    [InlineData("25|NA|NA|NA|NA|downloading", 25, 0, 0, 0, 0)]
    [InlineData("3221225472|NA|NA|NA|NA|finished", 3221225472L, 3221225472L, 100, 0, 0)]
    [InlineData("100|NA|75|NaN|-1|downloading", 100, 75, 100, 0, 0)]
    public void NumericProgress_ReportsBytesWithBoundedPercentAndNoLogSpam(
        string payload, long downloaded, long total, double percent, double speed, double eta)
    {
        var line = $"easyget-progress:{payload}";
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine(line);

        Assert.False(result.ShouldLog);
        Assert.False(result.IsFinalPath);
        Assert.NotNull(result.Progress);
        Assert.Equal(downloaded, result.Progress.Downloaded);
        Assert.Equal(total, result.Progress.Total);
        Assert.Equal(percent, result.Progress.Percent, precision: 5);
        Assert.Equal(speed, result.Progress.Speed, precision: 5);
        Assert.Equal(eta, result.Progress.Eta);
    }

    [Fact]
    public void NumericProgress_MalformedDataDoesNotResetUiOrLeakIntoLogs()
    {
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine("easyget-progress:42|unknown");

        Assert.False(result.ShouldLog);
        Assert.Null(result.Progress);
        Assert.Null(result.OutputPath);
    }

    [Fact]
    public void AfterMoveOutput_ReportsPathWithoutLogging()
    {
        const string path = @"C:\Downloads\教程 [Merger] (2).m4a";
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine("easyget-file:" + path);

        Assert.False(result.ShouldLog);
        Assert.True(result.IsFinalPath);
        Assert.Equal(path, result.OutputPath);
        Assert.Null(result.Progress);
    }

    [Fact]
    public void ParseProgressLine_LeavesEtaAtZeroWhenEtaTokenIsMalformed()
    {
        var progress = YtDlpOutputParser.ClassifyDownloadOutputLine("download:50.0% 1.00MiB/s ETA abc").Progress;

        Assert.NotNull(progress);
        Assert.Equal(50, progress!.Percent);
        Assert.Equal(0, progress.Eta);
    }

    [Fact]
    public void ParseProgressLine_UsesInvariantCultureForDecimalValues()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

            var progress = YtDlpOutputParser.ClassifyDownloadOutputLine("download:12.5% 1.50MiB/s ETA 00:01").Progress;

            Assert.NotNull(progress);
            Assert.Equal(12.5, progress!.Percent, precision: 3);
            Assert.Equal(1.5 * 1024 * 1024, progress.Speed, precision: 3);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void ParseProgressLine_KeepsPercentWhenSpeedIsUnknown()
    {
        var progress = YtDlpOutputParser.ClassifyDownloadOutputLine("download:33.3% Unknown B/s ETA 00:02").Progress;

        Assert.NotNull(progress);
        Assert.Equal(33.3, progress!.Percent, precision: 3);
        Assert.Equal(0, progress.Speed);
        Assert.Equal(2, progress.Eta);
    }

    [Fact]
    public void ParseProgressLine_KeepsPercentWhenEtaIsPlaceholder()
    {
        var progress = YtDlpOutputParser.ClassifyDownloadOutputLine("download:45.0% 1.00MiB/s ETA --:--").Progress;

        Assert.NotNull(progress);
        Assert.Equal(45, progress!.Percent);
        Assert.Equal(1.0 * 1024 * 1024, progress.Speed, precision: 3);
        Assert.Equal(0, progress.Eta);
    }

    [Fact]
    public void ParseProgressLine_AvoidsPerLineSpeedRegexAndEtaSplit()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "YtDlp", "YtDlpOutputParser.cs")));

        Assert.DoesNotContain("SpeedRegex().Match(speedStr)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("etaStr.Split(':')", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("01:02:03", 3723)]
    [InlineData("02:03", 123)]
    [InlineData("42", 42)]
    public void ParseProgressLine_ParsesEtaFormatsWithoutCulture(string eta, double expected)
    {
        var progress = YtDlpOutputParser.ClassifyDownloadOutputLine($"download:25.0% 1.00MiB/s ETA {eta}").Progress;

        Assert.NotNull(progress);
        Assert.Equal(expected, progress!.Eta);
    }

    [Theory]
    [InlineData("512.00B/s", 512)]
    [InlineData("1.00KiB/s", 1024)]
    [InlineData("1.50MiB/s", 1.5 * 1024 * 1024)]
    [InlineData("2.00GiB/s", 2.0 * 1024 * 1024 * 1024)]
    public void ParseProgressLine_ParsesBinarySpeedUnits(string speed, double expected)
    {
        var progress = YtDlpOutputParser.ClassifyDownloadOutputLine($"download:25.0% {speed} ETA 00:01").Progress;

        Assert.NotNull(progress);
        Assert.Equal(expected, progress!.Speed, precision: 3);
    }

    [Theory]
    [InlineData("download:45.0% 1.00MiB/s ETA 00:01", false)]
    [InlineData("[download] Destination: C:\\Videos\\sample.mp4", true)]
    [InlineData("[Merger] Merging formats into \"C:\\Videos\\sample.mp4\"", true)]
    [InlineData("[yt-dlp] completed: sample", true)]
    public void ShouldLogDownloadOutputLine_SkipsProgressTemplateLines(string line, bool expected)
    {
        Assert.Equal(expected, YtDlpOutputParser.ClassifyDownloadOutputLine(line).ShouldLog);
    }

    [Fact]
    public void ClassifyDownloadOutputLine_FastPathsTemplateProgressLines()
    {
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine("download:45.0% 1.00MiB/s ETA 00:01");

        Assert.NotNull(result.Progress);
        Assert.Equal(45, result.Progress!.Percent);
        Assert.Null(result.OutputPath);
        Assert.False(result.ShouldLog);
    }

    [Fact]
    public void ClassifyDownloadOutputLine_CapturesDestinationLines()
    {
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine("[download] Destination: C:\\Videos\\sample.mp4");

        Assert.Null(result.Progress);
        Assert.Equal("C:\\Videos\\sample.mp4", result.OutputPath);
        Assert.True(result.ShouldLog);
    }

    [Fact]
    public void ClassifyDownloadOutputLine_CapturesMergerLinesAndProgress()
    {
        var result = YtDlpOutputParser.ClassifyDownloadOutputLine("[Merger] Merging formats into \"C:\\Videos\\sample.mp4\"");

        Assert.NotNull(result.Progress);
        Assert.Equal(99, result.Progress!.Percent);
        Assert.Equal("C:\\Videos\\sample.mp4", result.OutputPath);
        Assert.True(result.ShouldLog);
    }

    [Fact]
    public void ParseOutputPath_GuardsMergerRegexWithCheapContains()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetRootPath(
            Path.Combine("src", "EasyGet.Infrastructure", "Engines", "YtDlp", "YtDlpOutputParser.cs"))).Replace("\r\n", "\n");

        Assert.DoesNotContain(
            "private static string? ParseOutputPath(string line)\n    {\n        var mergerMatch = MergerOutputRegex().Match(line);",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "if (line.Contains(\"[Merger]\", StringComparison.OrdinalIgnoreCase))\n        {\n            var mergerMatch = MergerOutputRegex().Match(line);",
            source,
            StringComparison.Ordinal);
    }
}

using EasyGet.Models;
using EasyGet.Services;
using EasyGet.ViewModels;
using Xunit;

namespace EasyGet.Tests;

public sealed class DesktopPolicyTests
{
    [Fact]
    public void ScheduleParsing_UsesExplicitTimeZoneAndRejectsNonexistentTimes()
    {
        var daylight = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 8),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1));
        var zone = TimeZoneInfo.CreateCustomTimeZone(
            "test", TimeSpan.FromHours(-5), "test", "standard", "daylight", [daylight]);
        var now = new DateTimeOffset(2026, 3, 8, 4, 0, 0, TimeSpan.Zero);
        Assert.False(DownloadSchedule.TryParse("2026-03-08 02:30", now, zone, out _, out var error));
        Assert.Contains("夏令时", error);
        Assert.True(DownloadSchedule.TryParse("2026-03-08 03:30", now, zone, out var scheduled, out _));
        Assert.Equal(TimeSpan.FromHours(-4), scheduled.Offset);
    }

    [Fact]
    public void RateScale_RoundsTiesDownAndClampsOutOfRangeSliderInput()
    {
        Assert.Equal(0, DownloadRateScale.RateAt(int.MinValue));
        Assert.Equal(512, DownloadRateScale.RateAt(DownloadRateScale.NearestStep(768)));
        Assert.Equal(1024, DownloadRateScale.RateAt(DownloadRateScale.NearestStep(769)));
        Assert.Equal(AppConfig.MaxGlobalDownloadRateLimitKilobytesPerSecond, DownloadRateScale.RateAt(int.MaxValue));
        Assert.Equal("不限速", DownloadRateScale.Display(0));
    }

    [Fact]
    public void SettingsPresentation_ReportsEffectiveConnectionCount()
    {
        var recommendation = DownloadPerformanceAdvisor.CreateRecommendation(8, 16L * 1024 * 1024 * 1024);
        var presenter = new DownloadPerformancePresenter(recommendation, 16, 8);
        var expected = recommendation.Assess(16, 8);
        Assert.Equal(expected.Risk.ToString(), presenter.PerformanceRiskLevel);
        Assert.Contains($"实际 {expected.EffectiveFragments} 分片", presenter.PerformanceStatusText);
        Assert.Contains(presenter.PerformanceEvaluationRows,
            row => row.CurrentValue == $"8 × {expected.EffectiveFragments} = {expected.CurrentPeakConnections}");
    }

    [Fact]
    public void BatchMerge_PreservesOriginalContentWhenNoLinksWereAdded()
    {
        const string input = "标题---https://example.test/one\r\n\r\n未完成的输入";
        var unchanged = BatchInputParser.Merge(input, "https://example.test/one");
        Assert.False(unchanged.Changed);
        Assert.Equal(input, unchanged.Text);
        var merged = BatchInputParser.Merge(input, "https://example.test/two https://example.test/three");
        Assert.True(merged.Changed);
        var items = BatchInputParser.Parse(merged.Text, out var summary);
        Assert.Equal("标题", items[0].Title);
        Assert.Equal(3, items.Count);
        Assert.Contains("1 行无效", summary);
    }

    [Fact]
    public void BatchTaskFactory_UsesReservedIdAndPreservesPlaylistPositions()
    {
        var subscription = new CollectionSubscription { Id = 5, Subtitle = "auto" };
        var batch = new DownloadBatchContext("batch", "合集", "out", "专栏");
        var factory = new BatchTaskFactory("mp4", "1080", "out", batch, subscription, true, true, 1);
        var reserved = new DownloadTask();
        var info = new VideoInfo { Url = "https://example.test/1", Title = "原始名称" };
        var item = new ConfirmedBatchItem(info.Url, "  用户名称 ", info, 12, 50, "item", []);
        var (task, metadata) = factory.CreatePrimary(item, 0, reserved);
        Assert.Same(reserved, task);
        Assert.Same(info, metadata);
        Assert.Equal("用户名称", task.Title);
        Assert.Equal(12, task.CollectionItemIndex);
        Assert.Equal(50, task.CollectionItemCount);
        Assert.Equal(5, task.CollectionSubscriptionId);
        Assert.Equal("item", task.CollectionEntryKey);
        Assert.Equal("auto", task.Subtitle);

        var (attachment, attachmentInfo) = factory.CreateResource(new MediaResourceInfo
        {
            Url = "https://example.test/course%20notes.pdf?download=true",
            Extension = "pdf",
            MimeType = "application/pdf"
        });
        Assert.Equal("course notes.pdf", attachment.Title);
        Assert.True(attachment.IsNonVideoResource);
        Assert.True(attachmentInfo.IsResource);
        Assert.Equal(task.BatchId, attachment.BatchId);
        Assert.Equal(0, attachment.CollectionSubscriptionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recovery_PreservesAlreadyEnqueuedPrimaryWhenAttachmentFails(bool primaryEnqueued)
    {
        var current = new DownloadTask { CollectionEntryKey = "current" };
        var next = new DownloadTask { CollectionEntryKey = "next" };
        var remaining = new ConfirmedBatchItem("https://example.test/next", "next", null, 2, 2, "next", []);
        var changes = BatchSubscriptionPlan.RecoverUnqueued(current, primaryEnqueued, [remaining],
            new Dictionary<string, DownloadTask> { ["next"] = next });
        Assert.Equal(primaryEnqueued ? 1 : 2, changes.Count);
        if (!primaryEnqueued)
        {
            Assert.Equal(CollectionSubscriptionItemState.Failed, changes[0].State);
            Assert.Equal(current.Id, changes[0].ExpectedTaskId);
        }
        Assert.Equal(CollectionSubscriptionItemState.New, changes[^1].State);
        Assert.Equal(next.Id, changes[^1].ExpectedTaskId);
    }

    [Fact]
    public void HistoryGrouping_ResolvesSelectionAndFallsBackWhenBatchDisappears()
    {
        var single = new DownloadHistory { Url = "https://example.test/one", Title = "one" };
        var first = new DownloadHistory { BatchId = "x", BatchName = "collection", Title = "first" };
        var second = new DownloadHistory { BatchId = "x", BatchName = "collection", Title = "second" };
        var selected = HistoryGrouping.Build([first, single, second], "batch:x");
        Assert.Equal(2, selected.VisibleCount);
        Assert.Same(selected.SelectedBatch, Assert.Single(selected.Groups));
        Assert.Equal([first, second], selected.SelectedBatch!.Items);

        var fallback = HistoryGrouping.Build([single], "batch:x");
        Assert.Null(fallback.SelectedBatch);
        Assert.Same(single, Assert.Single(Assert.Single(fallback.Groups).Items));
        Assert.Empty(fallback.BatchFolders);
    }
}
